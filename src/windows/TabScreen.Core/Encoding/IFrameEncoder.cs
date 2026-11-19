namespace TabScreen.Core.Encoding;

/// <summary>
/// Turns BGRA frames into compressed, transport-ready images.
/// Implementations must be thread-safe for a single producer thread; the session
/// calls them serially.
/// </summary>
public interface IFrameEncoder : IDisposable
{
    /// <summary>Encoder name for diagnostics, e.g. "JPEG (GDI+)".</summary>
    string Name { get; }

    int OutputWidth { get; }

    int OutputHeight { get; }

    /// <summary>
    /// Encode one BGRA frame (top-down, given stride) into a self-contained encoded
    /// image. Returns null if this encoder cannot encode right now.
    /// </summary>
    byte[]? Encode(ReadOnlySpan<byte> bgra, int stride, long timestampTicks);
}

public enum FrameCodec
{
    /// <summary>Baseline JPEG. GPU-independent, decodable by every Android device.</summary>
    Jpeg,
}
