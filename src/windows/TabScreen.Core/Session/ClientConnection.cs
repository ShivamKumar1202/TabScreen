using System.Net.Sockets;
using TabScreen.Core.Diagnostics;
using TabScreen.Core.Input;
using TabScreen.Core.Protocol;

namespace TabScreen.Core.Session;

/// <summary>
/// One connected tablet. Video and control run on separate pumps so a slow frame
/// write never blocks input handling. The video queue is intentionally tiny: when
/// the client cannot keep up we drop frames rather than buffer latency.
/// </summary>
public sealed class ClientConnection
{
    private const int MaxQueuedFrames = 2;

    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly SemaphoreSlim _videoSignal = new(0, MaxQueuedFrames);
    private readonly object _queueGate = new();
    private readonly Queue<byte[]> _frames = new();
    private readonly Queue<byte[]> _control = new();
    private readonly SemaphoreSlim _controlSignal = new(0, 64);
    // Video, control and disconnect all write to the same NetworkStream from
    // different tasks. A NetworkStream does not serialise concurrent writes, so
    // two in-flight writes can interleave and corrupt packet framing on a real
    // (slower) link. Every write must hold this gate.
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly Queue<byte[]> _audio = new();
    private readonly SemaphoreSlim _audioSignal = new(0, 64);
    // Audio is far smaller than video but latency-sensitive, so it keeps a
    // shallow bounded queue: a backlog means the link cannot keep up and
    // dropping is better than letting playback drift further behind.
    private const int MaxQueuedAudioChunks = 24;
    private volatile bool _closed;
    private long _lastPacketTicks = Environment.TickCount64;
    private long _lastVideoWriteMs;
    private long _lastVideoWriteTicks = Environment.TickCount64;

    /// <summary>
    /// How long the most recent frame took to hand to the OS. Near zero means
    /// the link is keeping up; a large value means the socket buffer is full and
    /// frames are backing up. This is the congestion signal the server uses to
    /// shed quality instead of accumulating delay.
    /// </summary>
    public long LastVideoWriteMs => Interlocked.Read(ref _lastVideoWriteMs);

    /// <summary>Milliseconds since the last video write completed.</summary>
    public long MillisecondsSinceVideoWrite => Environment.TickCount64 - Interlocked.Read(ref _lastVideoWriteTicks);

    /// <summary>
    /// Set by the server to cancel just this connection's pumps. Used when a
    /// newer client takes over or the session is deemed dead; it must never
    /// stop the whole server.
    /// </summary>
    public Action? Shutdown { get; init; }

    /// <summary>
    /// Milliseconds since the client last sent anything. The tablet pings every
    /// couple of seconds, so a large value means it is gone even if the TCP
    /// socket has not reported a close.
    /// </summary>
    public long MillisecondsSinceLastPacket => Environment.TickCount64 - Interlocked.Read(ref _lastPacketTicks);

    /// <summary>
    /// True while the tablet is actually displaying the stream. When false the
    /// host stops sending frames — they would only queue in a buffer nobody is
    /// reading — and does not treat the client's silence as a failure.
    /// </summary>
    public bool ClientVisible { get; private set; } = true;

    public ClientConnection(TcpClient tcp, string hostName, int width, int height, int fps, string encoderName)
    {
        _tcp = tcp;
        _stream = tcp.GetStream();
        HostName = hostName;
        Width = width;
        Height = height;
        TargetFps = fps;
        EncoderName = encoderName;

        // Announce ourselves as soon as the client connects.
        EnqueueControl(PacketWriter.HelloAck(hostName, width, height, fps, encoderName));
    }

    public string HostName { get; }
    public int Width { get; }
    public int Height { get; }
    public int TargetFps { get; }
    public string EncoderName { get; }

    /// <summary>Enqueue a frame for sending. Returns false if the backlog is full (drop it).</summary>
    public bool TryEnqueueFrame(byte[] jpeg)
    {
        if (_closed) return false;
        var packet = PacketWriter.Frame(jpeg);
        lock (_queueGate)
        {
            if (_closed || _frames.Count >= MaxQueuedFrames) return false;
            _frames.Enqueue(packet);
        }
        try { _videoSignal.Release(); } catch (SemaphoreFullException) { } catch (ObjectDisposedException) { return false; }
        return true;
    }

    public void QueueStatus(SessionState state, string message, int fps, int kbps, int dropped, int rtt)
    {
        if (_closed) return;
        EnqueueControl(PacketWriter.Status(state, message, fps, kbps, dropped, rtt));
    }

    /// <summary>
    /// Announces the PCM format once, before the first audio packet, so the
    /// client can build its AudioTrack. Sent on the control queue.
    /// </summary>
    public void QueueAudioFormat(int sampleRate, int channels, int bitsPerSample)
    {
        if (_closed) return;
        EnqueueControl(PacketWriter.AudioFormat(sampleRate, channels, bitsPerSample));
    }

    /// <summary>Enqueues one PCM chunk. Drops the oldest when the client falls behind.</summary>
    public void TryEnqueueAudio(byte[] pcm)
    {
        if (_closed || pcm.Length == 0) return;
        var packet = PacketWriter.Audio(pcm);
        lock (_queueGate)
        {
            if (_closed) return;
            while (_audio.Count >= MaxQueuedAudioChunks) _audio.Dequeue();
            _audio.Enqueue(packet);
        }
        try { _audioSignal.Release(); } catch (SemaphoreFullException) { } catch (ObjectDisposedException) { }
    }

    /// <summary>Sends audio packets. Runs until cancellation or socket failure.</summary>
    public async Task PumpAudioAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested && !_closed)
            {
                await _audioSignal.WaitAsync(token).ConfigureAwait(false);
                byte[]? packet;
                lock (_queueGate) { packet = _audio.Count > 0 ? _audio.Dequeue() : null; }
                if (packet is null) continue;
                await WriteAsync(packet, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    private void EnqueueControl(byte[] packet)
    {
        if (_closed) return;
        lock (_queueGate)
        {
            if (_closed) return;
            if (_control.Count >= 64) _control.Dequeue();
            _control.Enqueue(packet);
        }
        try { _controlSignal.Release(); } catch (SemaphoreFullException) { } catch (ObjectDisposedException) { }
    }

    /// <summary>Sends video packets. Runs until cancellation or socket failure.</summary>
    public async Task PumpVideoAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested && !_closed)
            {
                await _videoSignal.WaitAsync(token).ConfigureAwait(false);
                byte[]? packet;
                lock (_queueGate) { packet = _frames.Count > 0 ? _frames.Dequeue() : null; }
                if (packet is null) continue;

                // Time the write: it grows when the socket buffer is full, which
                // is exactly the moment frames start arriving late on the tablet.
                long sw = Environment.TickCount64;
                await WriteAsync(packet, token).ConfigureAwait(false);
                Interlocked.Exchange(ref _lastVideoWriteMs, Environment.TickCount64 - sw);
                Interlocked.Exchange(ref _lastVideoWriteTicks, Environment.TickCount64);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// Sends queued control messages and reads inbound input/ping packets. This is
    /// the connection's control pump; it also handles the Hello handshake.
    /// </summary>
    public async Task PumpControlAsync(IInputSink? inputSink, StreamMetrics metrics, CancellationToken token)
    {
        var reader = new PacketReader(_stream);
        var sendTask = PumpControlSendAsync(token);
        try
        {
            while (!token.IsCancellationRequested)
            {
                var packet = await reader.ReadAsync(token).ConfigureAwait(false);
                if (packet is null) break; // clean EOF
                Interlocked.Exchange(ref _lastPacketTicks, Environment.TickCount64);

                try
                {
                    switch (packet.Type)
                    {
                        case MessageType.Hello:
                            var hello = PacketParser.ParseHello(packet);
                            if (hello.ProtocolMajor != Wire.ProtocolMajor)
                            {
                                EnqueueControl(PacketWriter.Disconnect(
                                    $"Protocol mismatch: host v{Wire.ProtocolMajor}, client v{hello.ProtocolMajor}."));
                            }
                            break;

                        case MessageType.Input:
                            if (inputSink is not null)
                            {
                                var ev = PacketParser.ParseInput(packet);
                                inputSink.Handle(ev);
                            }
                            break;

                        case MessageType.Text:
                            if (inputSink is not null && packet.Payload.Length > 0)
                            {
                                inputSink.HandleText(System.Text.Encoding.UTF8.GetString(packet.Payload));
                            }
                            break;

                        case MessageType.Ping:
                            long ts = PacketParser.ParseTimestamp(packet);
                            EnqueueControl(PacketWriter.Pong(ts));
                            break;

                        case MessageType.RequestKeyframe:
                            // JPEG is all-keyframe; nothing to do, but acknowledge by status.
                            break;

                        case MessageType.ClientVisibility:
                            ClientVisible = packet.Payload.Length == 0 || packet.Payload[0] != 0;
                            break;
                    }
                }
                catch (ProtocolException ex)
                {
                    // Bad packet: log and keep the connection alive.
                    _ = ex;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            try { await sendTask.ConfigureAwait(false); } catch { }
        }
    }

    private async Task PumpControlSendAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested && !_closed)
            {
                await _controlSignal.WaitAsync(token).ConfigureAwait(false);
                byte[]? packet;
                lock (_queueGate) { packet = _control.Count > 0 ? _control.Dequeue() : null; }
                if (packet is null) continue;
                await WriteAsync(packet, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    /// <summary>Writes one whole packet while holding the socket write gate.</summary>
    private async Task WriteAsync(byte[] packet, CancellationToken token)
    {
        await _writeLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await _stream.WriteAsync(packet, token).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task CloseAsync(string reason)
    {
        if (_closed) return;
        _closed = true;

        // Wake any pump blocked on a semaphore so per-connection tasks finish
        // instead of lingering until the whole server stops.
        try { _videoSignal.Release(); } catch (Exception) { }
        try { _controlSignal.Release(); } catch (Exception) { }
        try { _audioSignal.Release(); } catch (Exception) { }

        // Let an in-flight frame write finish first, otherwise the final
        // Disconnect packet can be spliced into the middle of a frame and the
        // client sees garbage instead of a clean close reason.
        bool locked = false;
        try
        {
            locked = await _writeLock.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            await _stream.WriteAsync(PacketWriter.Disconnect(reason)).ConfigureAwait(false);
        }
        catch { }
        finally
        {
            if (locked) _writeLock.Release();
        }

        // Cancel only after the goodbye has been written: cancelling first can
        // abort the write and the client sees a bare EOF instead of the reason.
        try { Shutdown?.Invoke(); } catch { }

        try { _tcp.Close(); } catch { }
    }
}
