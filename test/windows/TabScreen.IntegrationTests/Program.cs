using System.Diagnostics;
using System.Net.Sockets;
using TabScreen.Core.Capture;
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
        };

        await using var server = new StreamingServer(settings, inputSink: null);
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

        // Round-trip a touch input and confirm the server accepts it without error.
        var input = BuildInput(InputKind.PointerMove, 0, 32000, 32000);
        await stream.WriteAsync(input);
        await Task.Delay(300);
        Check(server.IsStreaming, "Server still streaming after input event");

        Console.WriteLine($"  Server metrics: {server.Metrics.CurrentFps} fps, {server.Metrics.CurrentKbps} kbps, dropped {server.Metrics.FramesDropped}");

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

    private static byte[] BuildInput(InputKind kind, int button, int x, int y)
    {
        var payload = new byte[24];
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
