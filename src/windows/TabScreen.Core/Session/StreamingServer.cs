using System.Net;
using System.Net.Sockets;
using TabScreen.Core.Audio;
using TabScreen.Core.Capture;
using TabScreen.Core.Diagnostics;
using TabScreen.Core.Encoding;
using TabScreen.Core.Input;
using TabScreen.Core.Protocol;

namespace TabScreen.Core.Session;

/// <summary>
/// The streaming server. Owns the capture/encode loop and one connection at a
/// time; a single tablet is the v1 design. Responsibilities are intentionally
/// narrow: capture, encode, fan out to the connected client, and dispatch input.
/// </summary>
public sealed class StreamingServer : IAsyncDisposable
{
    private readonly HostSettings _settings;
    private readonly MonitorInfo _monitor;
    private readonly StreamMetrics _metrics = new();
    private readonly IInputSink? _inputSink;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private Task? _captureTask;
    private Task? _heartbeatTask;
    private ClientConnection? _activeClient;
    private SystemAudioCapture? _audioCapture;
    // Guards only the active-client swap, never the session lifetime.
    private readonly object _clientLock = new();
    /// <summary>
    /// Generous backstop only. The tablet pings every 2 s while running, but a
    /// frozen/backgrounded Android process can go quiet for a long time without
    /// the user having gone away, so this must be well beyond any legitimate
    /// pause. TCP keepalive on the socket is the primary dead-peer detector.
    /// </summary>
    private const int ClientSilenceTimeoutMs = 90_000;
    private volatile bool _streaming;
    private volatile bool _paused;
    private int _outputWidth;
    private int _outputHeight;

    public StreamingServer(HostSettings settings, IInputSink? inputSink)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _monitor = settings.Monitor ?? throw new ArgumentException("A monitor must be selected.", nameof(settings));
        _inputSink = inputSink;
    }

    public StreamMetrics Metrics => _metrics;
    public bool IsStreaming => _streaming;
    public string? LastError { get; private set; }
    public string BackendName { get; private set; } = "(not started)";
    public int OutputWidth => _outputWidth;
    public int OutputHeight => _outputHeight;

    /// <summary>Quality currently being encoded at (may be below the requested value when congested).</summary>
    public int EncoderQuality { get; private set; }

    /// <summary>The quality the user asked for; the ceiling adaptive quality recovers to.</summary>
    public int EncoderBaseQuality { get; private set; }

    public event Action<SessionState, string>? StatusChanged;
    public event Action<string>? ClientConnected;
    public event Action<string>? ClientDisconnected;

    /// <summary>Starts listening and begins capture. Throws if no backend works.</summary>
    public void Start()
    {
        if (_streaming) return;

        // GDI+ lazy codec init is not thread-safe; do it once on the caller's
        // thread before the capture worker starts using it.
        Encoding.GdiPlusBootstrap.EnsureInitialized();

        (int w, int h) = ResolveOutputSize();
        _outputWidth = w;
        _outputHeight = h;

        // Do a dry-run selection up front so Start() fails loudly if capture is
        // impossible, instead of silently streaming black frames.
        var probeSelection = CaptureBackendSelector.Select(_monitor, _settings.CaptureBackend, _settings.TargetFps);
        BackendName = probeSelection.BackendName;
        probeSelection.Capture.Dispose();

        _cts = new CancellationTokenSource();
        var bindAddress = _settings.ListenOnLoopbackOnly ? IPAddress.Loopback : IPAddress.Any;
        _listener = new TcpListener(bindAddress, _settings.Port);
        _listener.Start();
        _streaming = true;
        _paused = false;
        LastError = null;
        _metrics.ResetRates();
        // Seed the quality readout from the configured value so the UI shows a
        // real number from the first tick rather than 0 until capture starts.
        EncoderQuality = Math.Clamp(_settings.JpegQuality, 10, 95);
        EncoderBaseQuality = EncoderQuality;

        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
        _captureTask = Task.Run(() => CaptureLoopAsync(_cts.Token));
        _heartbeatTask = Task.Run(() => HeartbeatLoopAsync(_cts.Token));

        RaiseStatus(SessionState.Streaming,
            $"Listening on {(bindAddress.Equals(IPAddress.Loopback) ? "127.0.0.1 (loopback only)" : "all interfaces")}:{_settings.Port} using {BackendName}.");
    }

    /// <summary>
    /// Starts system-audio loopback, but only while a client is connected. A
    /// host that listens continuously must not capture the desktop's audio
    /// around the clock: loopback feeds every sound on the machine to whoever
    /// is connected, and there is no point capturing with nobody listening.
    /// </summary>
    private void StartAudioForClient()
    {
        if (!_settings.ForwardAudio || _audioCapture is not null) return;
        try
        {
            var capture = new SystemAudioCapture();
            capture.DataAvailable += OnAudioData;
            capture.Start();
            _audioCapture = capture;
        }
        catch (Exception ex)
        {
            LastError = $"Audio unavailable: {ex.Message}";
            RaiseStatus(SessionState.Streaming, $"Streaming without audio: {ex.Message}");
        }
    }

    private void StopAudio()
    {
        var capture = _audioCapture;
        _audioCapture = null;
        if (capture is null) return;
        try { capture.DataAvailable -= OnAudioData; } catch { }
        try { capture.Dispose(); } catch { }
    }

    private void OnAudioData(byte[] pcm, int count)
    {
        var client = _activeClient;
        if (client is null) return;
        if (count == pcm.Length) client.TryEnqueueAudio(pcm);
    }

    public void SetPaused(bool paused)
    {
        _paused = paused;
        RaiseStatus(paused ? SessionState.Paused : SessionState.Streaming,
            paused ? "Privacy pause: no display data is being sent." : "Resumed.");
    }

    private (int Width, int Height) ResolveOutputSize()
    {
        int width = Math.Clamp(_settings.StreamWidth, 320, 3840);
        int height = _settings.StreamHeight > 0
            ? Math.Clamp(_settings.StreamHeight, 240, 2160)
            : (int)Math.Round(width * (double)_monitor.Height / _monitor.Width);

        // Keep dimensions even; some decoders dislike odd sizes.
        width -= width % 2;
        height -= height % 2;
        return (width, height);
    }

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener!.AcceptTcpClientAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException ex)
            {
                LastError = ex.Message;
                break;
            }

            client.NoDelay = true;
            // Let the OS prove a peer is dead instead of inferring it from
            // silence. Windows defaults would take ~2 hours; these values give a
            // much shorter, still reasonable, detection window.
            TryEnableKeepAlive(client);
            _ = Task.Run(() => HandleClientAsync(client, token), token);
        }
    }

    private static void TryEnableKeepAlive(TcpClient client)
    {
        try
        {
            var socket = client.Client;
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            // TCP_KEEPIDLE=30s, TCP_KEEPINTVL=10s, TCP_KEEPCNT=3 -> ~60s to detect.
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 30);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 10);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
        }
        catch
        {
            // Older platforms may not support every option; keepalive itself is
            // best-effort and the watchdog remains as a backstop.
        }
    }

    private async Task HandleClientAsync(TcpClient tcp, CancellationToken serverToken)
    {
        // Each connection gets its own lifetime token so a newer client can
        // cancel just this one. It must NOT be the server token, or taking over
        // from a replaced client would stop the whole server.
        using var connCts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
        var token = connCts.Token;

        var connection = new ClientConnection(tcp, _settings.HostName, _outputWidth, _outputHeight, _settings.TargetFps, BackendName)
        {
            Shutdown = () => { try { connCts.Cancel(); } catch { } },
        };

        ClientConnection? replaced = null;
        // Capture this before the socket is closed: reading RemoteEndPoint from a
        // closed TcpClient throws, which would skip the disconnect notification.
        string remote = "unknown";
        try { remote = tcp.Client.RemoteEndPoint?.ToString() ?? "unknown"; } catch { }
        lock (_clientLock)
        {
            // The swap is the only thing that needs to be atomic. Crucially it
            // is NOT held for the life of the session: an older client that
            // vanishes without closing its socket (a backgrounded tablet) must
            // never be able to block a new one from being accepted.
            replaced = _activeClient;
            _activeClient = connection;
        }

        if (replaced is not null)
        {
            await replaced.CloseAsync("Replaced by a newer connection.").ConfigureAwait(false);
        }

        try
        {
            ClientConnected?.Invoke(remote);

            StartAudioForClient();
            if (_audioCapture is { IsCapturing: true })
            {
                connection.QueueAudioFormat(_audioCapture.SampleRate, _audioCapture.Channels, SystemAudioCapture.BitsPerSample);
                _ = Task.Run(() => connection.PumpAudioAsync(token), token);
            }

            _ = Task.Run(() => connection.PumpVideoAsync(token), token);
            UsingClientWatchdog(connection, token, serverToken);
            await connection.PumpControlAsync(_inputSink, _metrics, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // Normal disconnect paths.
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
        }
        finally
        {
            lock (_clientLock)
            {
                if (ReferenceEquals(_activeClient, connection)) _activeClient = null;
            }
            _inputSink?.Handle(new InputEvent(InputKind.PointerUp, PointerButton.Left, 0, 0, 0, 0, 0, 0));
            await connection.CloseAsync("Session ended.").ConfigureAwait(false);
            // Capture audio only while someone is watching; stop it now that
            // this client is gone.
            StopAudio();
            ClientDisconnected?.Invoke(remote);
        }
    }

    /// <summary>
    /// Detects a client that vanished without closing its socket.
    ///
    /// This must not be trigger-happy. The tablet pings every two seconds while
    /// it runs, but Android can freeze the whole process for a while in the
    /// background, and Wi-Fi can stall — none of which means the user is gone.
    /// A short timeout here would disconnect a live tablet, which is far worse
    /// than holding a dead entry a little longer. TCP keepalive on the socket is
    /// the primary detector; this is only a generous backstop for the case where
    /// keepalive cannot help (for example a peer behind NAT that never answers).
    /// </summary>
    private void UsingClientWatchdog(ClientConnection connection, CancellationToken token, CancellationToken serverToken)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                while (!token.IsCancellationRequested && !serverToken.IsCancellationRequested)
                {
                    await Task.Delay(5000, token).ConfigureAwait(false);
                    // A client that told us it is hidden is not expected to send
                    // anything, and we are not sending frames either. Leave it
                    // alone; TCP keepalive still catches a peer that truly died.
                    if (!connection.ClientVisible) continue;
                    if (connection.MillisecondsSinceLastPacket > ClientSilenceTimeoutMs)
                    {
                        LastError = "The tablet stopped responding; its connection was closed.";
                        await connection.CloseAsync("Connection timed out.").ConfigureAwait(false);
                        break;
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
        }, token);
    }

    private async Task CaptureLoopAsync(CancellationToken token)
    {
        IScreenCapture capture;
        try
        {
            capture = CaptureBackendSelector.Select(_monitor, _settings.CaptureBackend, _settings.TargetFps).Capture;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            RaiseStatus(SessionState.Failed, ex.Message);
            return;
        }

        using (capture)
        using (var encoder = new JpegFrameEncoder(capture.Width, capture.Height, _outputWidth, _outputHeight, _settings.JpegQuality))
        {
            var frame = new byte[capture.Width * capture.Height * 4];
            int stride = capture.Width * 4;

            int targetFps = Math.Clamp(_settings.TargetFps, 1, 120);
            double frameBudgetMs = 1000.0 / targetFps;
            var pace = System.Diagnostics.Stopwatch.StartNew();
            long nextFrameAtMs = 0;

            // Congestion state. Quality is walked down when writes block and back
            // up when the link is comfortable, so the picture stays as sharp as
            // the link allows instead of frames piling up and arriving late.
            int baseQuality = Math.Clamp(_settings.JpegQuality, 10, 95);
            int minQuality = Math.Max(10, baseQuality - 45);
            int currentQuality = baseQuality;
            int stableWindows = 0;
            var congestionClock = System.Diagnostics.Stopwatch.StartNew();

            var logClock = System.Diagnostics.Stopwatch.StartNew();

            while (!token.IsCancellationRequested)
            {
                try
                {
                    var client = _activeClient;

                    if (_paused || client is null || !client.ClientVisible)
                    {
                        await Task.Delay(50, token).ConfigureAwait(false);
                        nextFrameAtMs = pace.ElapsedMilliseconds;
                        continue;
                    }

                    // Pace to the target frame rate. Without this the loop runs
                    // as fast as capture allows, which produces more data than
                    // the link can carry and makes TCP buffer it — the very
                    // thing that makes video arrive seconds after the input.
                    long nowMs = pace.ElapsedMilliseconds;
                    if (nowMs < nextFrameAtMs)
                    {
                        int wait = (int)(nextFrameAtMs - nowMs);
                        if (wait > 0) await Task.Delay(wait, token).ConfigureAwait(false);
                        continue;
                    }
                    // If we have fallen more than a frame behind, resynchronise
                    // rather than trying to catch up with a burst of stale frames.
                    if (nowMs - nextFrameAtMs > frameBudgetMs * 2)
                        nextFrameAtMs = nowMs;
                    nextFrameAtMs += (long)frameBudgetMs;

                    if (!capture.TryCapture(frame, stride, out long timestamp))
                    {
                        await Task.Delay(2, token).ConfigureAwait(false);
                        continue;
                    }

                    // Congestion: if the last write blocked, the link is saturated.
                    // Lower quality so frames get smaller; recovering raises it back.
                    if (congestionClock.ElapsedMilliseconds >= 1000)
                    {
                        congestionClock.Restart();
                        long writeMs = client.LastVideoWriteMs;
                        if (writeMs > (long)frameBudgetMs)
                        {
                            stableWindows = 0;
                            if (currentQuality > minQuality)
                            {
                                currentQuality = Math.Max(minQuality, currentQuality - 8);
                                encoder.SetQuality(currentQuality);
                            }
                        }
                        else if (++stableWindows >= 3)
                        {
                            stableWindows = 0;
                            if (currentQuality < baseQuality)
                            {
                                currentQuality = Math.Min(baseQuality, currentQuality + 4);
                                encoder.SetQuality(currentQuality);
                            }
                        }
                    }

                    byte[]? jpeg;
                    try
                    {
                        jpeg = encoder.Encode(frame, stride, timestamp);
                    }
                    catch (Exception ex)
                    {
                        LastError = ex.Message;
                        _metrics.OnFrameDropped();
                        await Task.Delay(50, token).ConfigureAwait(false);
                        continue;
                    }

                    if (jpeg is null) { _metrics.OnFrameDropped(); continue; }

                    if (!client.TryEnqueueFrame(jpeg))
                    {
                        _metrics.OnFrameDropped(); // client is behind; drop this frame
                    }
                    else
                    {
                        _metrics.OnFrameEncoded(jpeg.Length);
                    }

                    if (logClock.ElapsedMilliseconds >= 1000)
                    {
                        logClock.Restart();
                        EncoderQuality = currentQuality;
                        EncoderBaseQuality = baseQuality;
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    LastError = ex.Message;
                    RaiseStatus(SessionState.Failed, ex.Message);
                    // Capture backends can fail irrecoverably (e.g. access lost).
                    // Rebuild once before giving up.
                    await Task.Delay(500, token).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>
    /// Sends a small status packet every second, on its own task.
    ///
    /// This exists so the tablet can tell "nothing on screen changed" from
    /// "connection died" - a static desktop produces no frames at all, and a
    /// client that only ever hears frames would look dead. It runs independently
    /// of capture so it never interrupts encoding, and it is one tiny packet per
    /// second, not a per-frame cost.
    /// </summary>
    private async Task HeartbeatLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(1000, token).ConfigureAwait(false);
                var client = _activeClient;
                if (client is null) continue;

                _metrics.Tick();
                client.QueueStatus(
                    _paused ? SessionState.Paused : SessionState.Streaming,
                    _paused ? "Paused" : "Streaming",
                    _metrics.CurrentFps, _metrics.CurrentKbps,
                    (int)_metrics.FramesDropped, _metrics.RoundTripMs);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    private void RaiseStatus(SessionState state, string message)
    {
        StatusChanged?.Invoke(state, message);
        _activeClient?.QueueStatus(state, message, _metrics.CurrentFps, _metrics.CurrentKbps,
            (int)_metrics.FramesDropped, _metrics.RoundTripMs);
    }

    public async Task StopAsync()
    {
        if (!_streaming) return;
        _streaming = false;
        try { _cts?.Cancel(); } catch { /* ignore */ }
        try { _listener?.Stop(); } catch { /* ignore */ }

        if (_activeClient is not null)
        {
            await _activeClient.CloseAsync("Host stopped streaming.").ConfigureAwait(false);
            _activeClient = null;
        }

        StopAudio();

        try { if (_acceptTask is not null) await _acceptTask.ConfigureAwait(false); } catch { }
        try { if (_captureTask is not null) await _captureTask.ConfigureAwait(false); } catch { }
        try { if (_heartbeatTask is not null) await _heartbeatTask.ConfigureAwait(false); } catch { }

        _inputSink?.Handle(new InputEvent(InputKind.PointerUp, PointerButton.Left, 0, 0, 0, 0, 0, 0));
        RaiseStatus(SessionState.Idle, "Stopped.");
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _cts?.Dispose();
    }
}
