using System.Net;
using System.Net.Sockets;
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
    private ClientConnection? _activeClient;
    private readonly SemaphoreSlim _clientGate = new(1, 1);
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
        _listener = new TcpListener(IPAddress.Any, _settings.Port);
        _listener.Start();
        _streaming = true;
        _paused = false;
        LastError = null;
        _metrics.ResetRates();

        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
        _captureTask = Task.Run(() => CaptureLoopAsync(_cts.Token));

        RaiseStatus(SessionState.Streaming, $"Listening on port {_settings.Port} using {BackendName}.");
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
            _ = Task.Run(() => HandleClientAsync(client, token), token);
        }
    }

    private async Task HandleClientAsync(TcpClient tcp, CancellationToken token)
    {
        await _clientGate.WaitAsync(token).ConfigureAwait(false);
        var connection = new ClientConnection(tcp, _settings.HostName, _outputWidth, _outputHeight, _settings.TargetFps, BackendName);
        try
        {
            var previous = _activeClient;
            _activeClient = connection;
            if (previous is not null)
            {
                await previous.CloseAsync("Replaced by a newer connection.").ConfigureAwait(false);
            }

            string remote = tcp.Client.RemoteEndPoint?.ToString() ?? "unknown";
            ClientConnected?.Invoke(remote);

            _ = Task.Run(() => connection.PumpVideoAsync(token), token);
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
            if (ReferenceEquals(_activeClient, connection)) _activeClient = null;
            _inputSink?.Handle(new InputEvent(InputKind.PointerUp, PointerButton.Left, 0, 0, 0, 0, 0, 0));
            await connection.CloseAsync("Session ended.").ConfigureAwait(false);
            ClientDisconnected?.Invoke(tcp.Client.RemoteEndPoint?.ToString() ?? "unknown");
            _clientGate.Release();
        }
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
            var statusClock = System.Diagnostics.Stopwatch.StartNew();

            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (_paused)
                    {
                        await Task.Delay(100, token).ConfigureAwait(false);
                        continue;
                    }

                    var client = _activeClient;
                    if (client is null)
                    {
                        await Task.Delay(50, token).ConfigureAwait(false);
                        continue;
                    }

                    if (!capture.TryCapture(frame, stride, out long timestamp))
                    {
                        await Task.Delay(5, token).ConfigureAwait(false);
                        continue;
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

                    if (statusClock.ElapsedMilliseconds >= 1000)
                    {
                        statusClock.Restart();
                        _metrics.Tick();
                        client.QueueStatus(
                            SessionState.Streaming, "Streaming",
                            _metrics.CurrentFps, _metrics.CurrentKbps, (int)_metrics.FramesDropped, _metrics.RoundTripMs);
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

        try { if (_acceptTask is not null) await _acceptTask.ConfigureAwait(false); } catch { }
        try { if (_captureTask is not null) await _captureTask.ConfigureAwait(false); } catch { }

        _inputSink?.Handle(new InputEvent(InputKind.PointerUp, PointerButton.Left, 0, 0, 0, 0, 0, 0));
        RaiseStatus(SessionState.Idle, "Stopped.");
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _cts?.Dispose();
        _clientGate.Dispose();
    }
}
