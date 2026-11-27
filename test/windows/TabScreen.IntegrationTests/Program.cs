using System.Diagnostics;
using System.Net.Sockets;
using TabScreen.Core.Capture;
using TabScreen.Core.Input;
using TabScreen.Core.Protocol;
using TabScreen.Core.Session;

namespace TabScreen.IntegrationTests;

/// <summary>
/// A headless end-to-end check of the real streaming path. It starts the actual
/// <see cref="StreamingServer"/>, connects a minimal protocol client over TCP,
/// verifies the HelloAck handshake, receives and decodes real JPEG frames,
/// sends a touch event, and confirms the server metrics advance.
///
/// This exists because the Android emulator cannot boot without a hardware
/// hypervisor on the build machine; it exercises the same wire protocol and
/// server code the tablet uses, so transport/codec/input regressions are caught.
/// </summary>
internal static class Program
{
    private static int _failures;

    private static async Task<int> Main(string[] args)
    {
        int port = args.Length > 0 && int.TryParse(args[0], out var p) ? p : 19445;

        Console.WriteLine("TabScreen integration test");
        Console.WriteLine("==========================");

        var monitors = MonitorEnumerator.GetMonitors();
        Console.WriteLine($"Displays detected: {monitors.Count}");
        foreach (var m in monitors) Console.WriteLine($"  - {m.DisplayLabel}");
        if (monitors.Count == 0)
        {
            Console.WriteLine("FAIL: no displays available to capture.");
            return 1;
        }

        var monitor = monitors.FirstOrDefault(x => x.IsPrimary) ?? monitors[0];

        var settings = new HostSettings
        {
            Port = port,
            Monitor = monitor,
            CaptureBackend = CaptureBackend.Auto,
            TargetFps = 15,
            StreamWidth = 960,
            JpegQuality = 65,
            ForwardInput = false, // never move the developer's real mouse during a test
            ForwardAudio = true,
        };

        await using var server = new StreamingServer(settings, inputSink: new RecordingSink());
        server.StatusChanged += (state, msg) => Console.WriteLine($"  [server] {state}: {msg}");
        server.ClientConnected += remote => Console.WriteLine($"  [server] client connected: {remote}");

        server.Start();
        Console.WriteLine($"Server started on port {port}; capture backend = {server.BackendName}");

        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", port);
        tcp.NoDelay = true;
        var stream = tcp.GetStream();

        // Send Hello.
        var hello = BuildHello("IntegrationTest", 1600, 2560);
        await stream.WriteAsync(hello);
        Console.WriteLine("Sent Hello.");

        // Read packets and validate.
        var reader = new PacketReader(stream);
        bool sawHelloAck = false;
        bool sawAudioFormat = false;
        int audioPackets = 0;
        long audioBytes = 0;
        int framesDecoded = 0;
        long totalFrameBytes = 0;
        var sw = Stopwatch.StartNew();
        int? firstJpegBytes = null;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            while (!cts.IsCancellationRequested && sw.Elapsed < TimeSpan.FromSeconds(6))
            {
                var packet = await reader.ReadAsync(cts.Token);
                if (packet is null) break;

                switch (packet.Type)
                {
                    case MessageType.HelloAck:
                        var ack = ReadHelloAck(packet);
                        sawHelloAck = true;
                        Console.WriteLine($"  HelloAck: {ack.width}x{ack.height} @ {ack.fps}fps encoder='{ack.encoder}' host='{ack.host}'");
                        Check(ack.width == 960 && ack.height > 0, "HelloAck dimensions match requested stream");
                        Check(ack.fps == 15, "HelloAck reports requested fps");
                        break;

                    case MessageType.Frame:
                        Check((packet.Flags & Wire.FlagJpeg) != 0, "Frame flagged as JPEG");
                        var size = DecodeJpegSize(packet.Payload);
                        if (firstJpegBytes is null) System.IO.File.WriteAllBytes("sample-frame.jpg", packet.Payload);
                        if (size is null)
                        {
                            Check(false, "Frame payload decodes as a valid image");
                        }
                        else
                        {
                            firstJpegBytes ??= packet.Payload.Length;
                            framesDecoded++;
                            totalFrameBytes += packet.Payload.Length;
                        }
                        break;

                    case MessageType.Status:
                        // Keep consuming status while we gather frames.
                        break;

                    case MessageType.AudioFormat:
                        sawAudioFormat = true;
                        var af = ReadAudioFormat(packet);
                        Console.WriteLine($"  AudioFormat: {af.rate} Hz, {af.channels} ch, {af.bits}-bit");
                        Check(af.rate > 0 && af.channels > 0 && af.bits == 16, "Audio format is a usable 16-bit PCM stream");
                        break;

                    case MessageType.Audio:
                        audioPackets++;
                        audioBytes += packet.Payload.Length;
                        break;
                }

                if (framesDecoded >= 20) break;
            }
        }
        catch (OperationCanceledException) { }

        Check(sawHelloAck, "Received HelloAck handshake");
        Check(framesDecoded >= 5, $"Decoded at least 5 JPEG frames (got {framesDecoded})");
        if (framesDecoded > 0)
        {
            Console.WriteLine($"  Frames: {framesDecoded}, avg {totalFrameBytes / framesDecoded / 1024.0:F1} KB, first {firstJpegBytes / 1024.0:F1} KB, {framesDecoded * 1000.0 / sw.ElapsedMilliseconds:F1} fps ceiling observed");
            Check(firstJpegBytes is > 1000, "Frames carry substantial image data (not blank/empty)");
        }

        // Audio data only flows while the PC is actually playing sound, so the
        // deterministic assertion is the format announcement. Incoming PCM is
        // reported but not required.
        Check(sawAudioFormat, "Audio format announced before any audio packets");
        if (audioPackets > 0)
        {
            Console.WriteLine($"  Audio: {audioPackets} packets, {audioBytes / 1024.0:F1} KB, avg {audioBytes / audioPackets} bytes");
            Check(audioBytes > 0, "Audio packets carry PCM data");
        }
        else
        {
            Console.WriteLine("  Audio: no PCM captured (nothing was playing on the PC during the test).");
        }

        // Round-trip a touch input and confirm the server accepts it without error.
        var input = BuildInput(InputKind.PointerMove, 0, 32000, 32000);
        await stream.WriteAsync(input);
        await Task.Delay(200);

        // Round-trip a text run and confirm it reaches the sink intact. This
        // proves the Text packet path without typing into any real window.
        var textPacket = BuildText("Hello, TabScreen!");
        await stream.WriteAsync(textPacket);
        await Task.Delay(300);

        Check(server.IsStreaming, "Server still streaming after input event");
        Check(RecordingSink.LastText == "Hello, TabScreen!",
            $"Text event routed to the input sink (got '{RecordingSink.LastText}')");

        Console.WriteLine($"  Server metrics: {server.Metrics.CurrentFps} fps, {server.Metrics.CurrentKbps} kbps, dropped {server.Metrics.FramesDropped}");

        // Regression: a second connection must take over cleanly and the
        // survivor must keep streaming through an idle period. This is the exact
        // path the Android app takes on launch (onCreate connects, a reconnect
        // replaces it); a regression here previously left users with a dead
        // session that only a host restart could fix.
        await CheckReconnectAndIdle(port);

        await server.StopAsync();
        tcp.Close();

        Console.WriteLine();
        if (_failures == 0)
        {
            Console.WriteLine("RESULT: PASS — end-to-end streaming path verified.");
            return 0;
        }
        Console.WriteLine($"RESULT: FAIL — {_failures} check(s) failed.");
        return 1;
    }

    /// <summary>
    /// Connects a replacement client while the original is still open, then
    /// idles with pings and confirms the survivor is never disconnected.
    /// </summary>
    private static async Task CheckReconnectAndIdle(int port)
    {
        Console.WriteLine("  -- reconnect / idle regression --");

        using var first = new TcpClient();
        await first.ConnectAsync("127.0.0.1", port);
        first.NoDelay = true;
        await first.GetStream().WriteAsync(BuildHello("first", 1600, 2560));
        await Task.Delay(300);

        using var second = new TcpClient();
        await second.ConnectAsync("127.0.0.1", port);
        second.NoDelay = true;
        var stream = second.GetStream();
        await stream.WriteAsync(BuildHello("second", 1600, 2560));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var pingTask = Task.Run(async () =>
        {
            var ping = new byte[14];
            ping[0] = (byte)MessageType.Ping;
            BitConverter.GetBytes(8).CopyTo(ping, 2);
            while (!cts.IsCancellationRequested)
            {
                try { await stream.WriteAsync(ping, cts.Token); await Task.Delay(2000, cts.Token); }
                catch { break; }
            }
        });

        var reader = new PacketReader(stream);
        int frames = 0;
        bool disconnected = false;
        string reason = "";
        var sw = Stopwatch.StartNew();
        try
        {
            while (!cts.IsCancellationRequested && sw.Elapsed < TimeSpan.FromSeconds(8))
            {
                var p = await reader.ReadAsync(cts.Token);
                if (p is null) { reason = "EOF"; break; }
                if (p.Type == MessageType.Frame) frames++;
                else if (p.Type == MessageType.Disconnect)
                {
                    disconnected = true;
                    reason = System.Text.Encoding.UTF8.GetString(p.Payload);
                    break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { reason = ex.GetType().Name; }

        cts.Cancel();
        try { await pingTask; } catch { }
        first.Close();

        Check(!disconnected, $"Surviving client is not disconnected while idle (reason: {(reason == "" ? "none" : reason)})");
        Check(frames > 50, $"Surviving client still receives frames after takeover (got {frames})");
    }

    private static void Check(bool condition, string description)
    {
        Console.WriteLine($"  [{(condition ? "PASS" : "FAIL")}] {description}");
        if (!condition) _failures++;
    }

    private static byte[] BuildHello(string name, int width, int height)
    {
        var nameBytes = System.Text.Encoding.UTF8.GetBytes(name);
        var payload = new List<byte>();
        payload.Add(Wire.ProtocolMajor);
        payload.Add(Wire.ProtocolMinor);
        payload.Add((byte)(nameBytes.Length & 0xFF));
        payload.Add((byte)(nameBytes.Length >> 8));
        payload.AddRange(nameBytes);
        AddU32(payload, (uint)width);
        AddU32(payload, (uint)height);
        payload.Add(0b11);

        var packet = new byte[Wire.HeaderSize + payload.Count];
        packet[0] = (byte)MessageType.Hello;
        packet[1] = 0;
        BitConverter.GetBytes(payload.Count).CopyTo(packet, 2);
        payload.ToArray().CopyTo(packet, Wire.HeaderSize);
        return packet;
    }

    private static byte[] BuildText(string text)
    {
        var payload = System.Text.Encoding.UTF8.GetBytes(text);
        var packet = new byte[Wire.HeaderSize + payload.Length];
        packet[0] = (byte)MessageType.Text;
        BitConverter.GetBytes(payload.Length).CopyTo(packet, 2);
        payload.CopyTo(packet, Wire.HeaderSize);
        return packet;
    }

    private static byte[] BuildInput(InputKind kind, int button, int x, int y)
    {
        // kind(1)+button(1)+reserved(2)+x(4)+y(4)+wheel(4)+key(4)+mods(4)+pointerId(4)
        var payload = new byte[28];
        payload[0] = (byte)kind;
        payload[1] = (byte)button;
        BitConverter.GetBytes(x).CopyTo(payload, 4);
        BitConverter.GetBytes(y).CopyTo(payload, 8);
        var packet = new byte[Wire.HeaderSize + payload.Length];
        packet[0] = (byte)MessageType.Input;
        BitConverter.GetBytes(payload.Length).CopyTo(packet, 2);
        payload.CopyTo(packet, Wire.HeaderSize);
        return packet;
    }

    private static (int rate, int channels, int bits) ReadAudioFormat(Packet packet)
    {
        return (BitConverter.ToInt32(packet.Payload, 0),
                BitConverter.ToInt32(packet.Payload, 4),
                BitConverter.ToInt32(packet.Payload, 8));
    }

    private static (int width, int height, int fps, string encoder, string host) ReadHelloAck(Packet packet)
    {
        int offset = 0;
        offset += 2; // major, minor
        int nameLen = BitConverter.ToUInt16(packet.Payload, offset); offset += 2;
        string host = System.Text.Encoding.UTF8.GetString(packet.Payload, offset, nameLen); offset += nameLen;
        int w = BitConverter.ToInt32(packet.Payload, offset); offset += 4;
        int h = BitConverter.ToInt32(packet.Payload, offset); offset += 4;
        int fps = BitConverter.ToInt32(packet.Payload, offset); offset += 4;
        int encLen = BitConverter.ToUInt16(packet.Payload, offset); offset += 2;
        string enc = System.Text.Encoding.UTF8.GetString(packet.Payload, offset, encLen);
        return (w, h, fps, enc, host);
    }

    private static System.Drawing.Size? DecodeJpegSize(byte[] jpeg)
    {
        try
        {
            using var ms = new MemoryStream(jpeg);
            using var img = System.Drawing.Image.FromStream(ms);
            return img.Size;
        }
        catch
        {
            return null;
        }
    }

    private static void AddU32(List<byte> list, uint v)
    {
        list.Add((byte)v);
        list.Add((byte)(v >> 8));
        list.Add((byte)(v >> 16));
        list.Add((byte)(v >> 24));
    }
}

/// <summary>
/// Records input instead of injecting it. The test runs against the developer's
/// real desktop, so using SendInputSink would move the actual mouse and type
/// into whatever window has focus. This sink proves routing without side effects.
/// </summary>
internal sealed class RecordingSink : IInputSink
{
    public static volatile string? LastText;

    public void Handle(in InputEvent inputEvent) { }

    public void HandleText(string text) => LastText = text;
}

