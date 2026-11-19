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
    private volatile bool _closed;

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
                await _stream.WriteAsync(packet, token).ConfigureAwait(false);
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

                        case MessageType.Ping:
                            long ts = PacketParser.ParseTimestamp(packet);
                            EnqueueControl(PacketWriter.Pong(ts));
                            break;

                        case MessageType.RequestKeyframe:
                            // JPEG is all-keyframe; nothing to do, but acknowledge by status.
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
                await _stream.WriteAsync(packet, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    public async Task CloseAsync(string reason)
    {
        if (_closed) return;
        _closed = true;

        // Wake any pump blocked on a semaphore so per-connection tasks finish
        // instead of lingering until the whole server stops.
        try { _videoSignal.Release(); } catch (Exception) { }
        try { _controlSignal.Release(); } catch (Exception) { }

        try { await _stream.WriteAsync(PacketWriter.Disconnect(reason)).ConfigureAwait(false); } catch { }
        try { _tcp.Close(); } catch { }
    }
}
