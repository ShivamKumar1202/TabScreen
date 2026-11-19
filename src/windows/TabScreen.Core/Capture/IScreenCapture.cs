namespace TabScreen.Core.Capture;

/// <summary>
/// A backend that can grab the current desktop image.
/// Backends are not guaranteed to be available on every machine, so callers must
/// probe with <see cref="Probe"/> and fall back (see <see cref="CaptureBackendSelector"/>).
/// </summary>
public interface IScreenCapture : IDisposable
{
    /// <summary>Human-readable backend name, e.g. "DXGI Desktop Duplication".</summary>
    string Name { get; }

    int Width { get; }

    int Height { get; }

    /// <summary>
    /// Check that this backend can actually produce non-blank frames right now.
    /// Never throw; return a reason on failure so the session can report it.
    /// </summary>
    CaptureProbeResult Probe();

    /// <summary>
    /// Capture one frame into a 32-bit BGRA buffer laid out top-down with the given
    /// stride. Returns false if no new frame is available yet (the caller should retry).
    /// The buffer must be at least <c>Height * stride</c> bytes.
    /// </summary>
    bool TryCapture(byte[] destination, int stride, out long timestampTicks);
}

public readonly record struct CaptureProbeResult(bool Available, string Detail)
{
    public static CaptureProbeResult Ok(string detail) => new(true, detail);
    public static CaptureProbeResult Fail(string detail) => new(false, detail);
}
