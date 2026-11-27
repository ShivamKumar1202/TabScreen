using TabScreen.Core.Capture;

namespace TabScreen.Core.Session;

/// <summary>User-selected configuration for a streaming session.</summary>
public sealed record HostSettings
{
    public int Port { get; init; } = Protocol.Wire.DefaultPort;
    public MonitorInfo? Monitor { get; init; }
    public CaptureBackend CaptureBackend { get; init; } = CaptureBackend.Auto;
    public int TargetFps { get; init; } = 30;
    public int StreamWidth { get; init; } = 1600;
    /// <summary>0 means "derive from the monitor aspect ratio".</summary>
    public int StreamHeight { get; init; }
    public int JpegQuality { get; init; } = 70;
    public bool ForwardInput { get; init; } = true;

    /// <summary>Stream the PC's system audio (WASAPI loopback) to the tablet.</summary>
    public bool ForwardAudio { get; init; } = true;

    /// <summary>
    /// Bind the listener to 127.0.0.1 instead of all interfaces. Use this when
    /// the only intended path in is an SSH tunnel: the port is then unreachable
    /// from the network, so there is no unencrypted surface to find.
    /// </summary>
    public bool ListenOnLoopbackOnly { get; init; }

    public string HostName { get; init; } = Environment.MachineName;
}
