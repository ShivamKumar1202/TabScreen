using System.Diagnostics;

namespace TabScreen.Core.Diagnostics;

/// <summary>Rolling session metrics shared with the UI and sent to the client.</summary>
public sealed class StreamMetrics
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _framesEncoded;
    private long _framesDropped;
    private long _bytesSent;
    private long _lastWindowTicks;
    private long _lastFrames;
    private long _lastBytes;
    private int _roundTripMs;
    private readonly object _gate = new();

    public int CurrentFps { get; private set; }
    public int CurrentKbps { get; private set; }
    public long FramesEncoded => Interlocked.Read(ref _framesEncoded);
    public long FramesDropped => Interlocked.Read(ref _framesDropped);
    public int RoundTripMs => Volatile.Read(ref _roundTripMs);

    public void OnFrameEncoded(int byteCount)
    {
        Interlocked.Increment(ref _framesEncoded);
        Interlocked.Add(ref _bytesSent, byteCount);
    }

    public void OnFrameDropped() => Interlocked.Increment(ref _framesDropped);

    public void OnRoundTrip(int ms) => Volatile.Write(ref _roundTripMs, Math.Max(0, ms));

    /// <summary>Recompute per-second rates. Call roughly once per second.</summary>
    public void Tick()
    {
        lock (_gate)
        {
            long now = _clock.ElapsedTicks;
            double seconds = (now - _lastWindowTicks) / (double)Stopwatch.Frequency;
            if (seconds < 0.25) return;

            long frames = Interlocked.Read(ref _framesEncoded);
            long bytes = Interlocked.Read(ref _bytesSent);
            CurrentFps = (int)Math.Round((frames - _lastFrames) / seconds);
            CurrentKbps = (int)Math.Round((bytes - _lastBytes) * 8.0 / 1000.0 / seconds);

            _lastWindowTicks = now;
            _lastFrames = frames;
            _lastBytes = bytes;
        }
    }

    public void ResetRates()
    {
        lock (_gate)
        {
            _lastWindowTicks = _clock.ElapsedTicks;
            _lastFrames = Interlocked.Read(ref _framesEncoded);
            _lastBytes = Interlocked.Read(ref _bytesSent);
            CurrentFps = 0;
            CurrentKbps = 0;
        }
    }
}
