namespace TabScreen.Core.Capture;

/// <summary>
/// Captures a monitor with GDI (BitBlt into a DIB section). This path is
/// deliberately GPU-independent: it keeps working on hybrid-graphics laptops and
/// remote/streamed sessions where DXGI Desktop Duplication reports
/// DXGI_ERROR_UNSUPPORTED. It costs a CPU copy per frame, which is an acceptable
/// trade for reliability at 720p–1080p mirror resolutions.
/// </summary>
public sealed class GdiScreenCapture : IScreenCapture
{
    private readonly MonitorInfo _monitor;
    private readonly int _stride;
    private readonly byte[] _scratch;
    private readonly IntPtr _screenDc;
    private readonly IntPtr _memoryDc;
    private readonly IntPtr _dibSection;
    private readonly IntPtr _dibBits;
    private readonly bool _compositeCursor;
    private readonly long _refreshIntervalTicks;
    private long _lastCaptureTicks;
    private bool _disposed;

    public GdiScreenCapture(MonitorInfo monitor, int targetFps, bool compositeCursor = true)
    {
        _monitor = monitor ?? throw new ArgumentNullException(nameof(monitor));
        _compositeCursor = compositeCursor;
        Width = monitor.Width;
        Height = monitor.Height;
        _stride = Width * 4;
        _scratch = new byte[_stride * Height];
        _refreshIntervalTicks = targetFps > 0 ? System.Diagnostics.Stopwatch.Frequency / targetFps : 0;

        _screenDc = NativeMethods.GetDC(IntPtr.Zero);
        if (_screenDc == IntPtr.Zero)
        {
            throw new InvalidOperationException("GetDC(nullptr) failed; no interactive desktop available.");
        }

        _memoryDc = NativeMethods.CreateCompatibleDC(_screenDc);
        var bmi = new NativeMethods.BITMAPINFO
        {
            bmiHeader = new NativeMethods.BITMAPINFOHEADER
            {
                biSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
                biWidth = Width,
                biHeight = -Height, // top-down
                biPlanes = 1,
                biBitCount = 32,
                biCompression = NativeMethods.BI_RGB,
            }
        };

        _dibSection = NativeMethods.CreateDIBSection(_screenDc, ref bmi, NativeMethods.DIB_RGB_COLORS, out _dibBits, IntPtr.Zero, 0);
        if (_dibSection == IntPtr.Zero)
        {
            NativeMethods.DeleteDC(_memoryDc);
            NativeMethods.ReleaseDC(IntPtr.Zero, _screenDc);
            throw new InvalidOperationException("CreateDIBSection failed.");
        }

        NativeMethods.SelectObject(_memoryDc, _dibSection);
    }

    public string Name => "GDI BitBlt";

    public int Width { get; }

    public int Height { get; }

    public CaptureProbeResult Probe()
    {
        try
        {
            CopyToScratch();
            return CaptureProbeResult.Ok($"{Width}×{Height}");
        }
        catch (Exception ex)
        {
            return CaptureProbeResult.Fail(ex.Message);
        }
    }

    public bool TryCapture(byte[] destination, int stride, out long timestampTicks)
    {
        timestampTicks = 0;
        if (_disposed) return false;

        // Rate-limit to the requested frame pacing; BitBlt is cheap but not free.
        if (_refreshIntervalTicks > 0)
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (now - _lastCaptureTicks < _refreshIntervalTicks) return false;
            _lastCaptureTicks = now;
        }

        if (stride != _stride || destination.Length < _stride * Height)
        {
            throw new ArgumentException($"Destination must be {_stride * Height} bytes with stride {_stride}.", nameof(destination));
        }

        CopyToScratch();
        Buffer.BlockCopy(_scratch, 0, destination, 0, _scratch.Length);
        timestampTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        return true;
    }

    private void CopyToScratch()
    {
        bool ok = NativeMethods.BitBlt(
            _memoryDc, 0, 0, Width, Height,
            _screenDc, _monitor.X, _monitor.Y,
            NativeMethods.SRCCOPY);
        if (!ok)
        {
            throw new InvalidOperationException("BitBlt failed; the desktop may be locked or the session disconnected.");
        }

        if (_compositeCursor)
        {
            CompositeCursor();
        }

        System.Runtime.InteropServices.Marshal.Copy(_dibBits, _scratch, 0, _scratch.Length);
    }

    private void CompositeCursor()
    {
        var ci = new NativeMethods.CURSORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.CURSORINFO>() };
        if (!NativeMethods.GetCursorInfo(ref ci) || ci.flags != NativeMethods.CURSOR_SHOWING || ci.hCursor == IntPtr.Zero)
        {
            return;
        }

        int localX = ci.ptScreenPos.X - _monitor.X;
        int localY = ci.ptScreenPos.Y - _monitor.Y;
        if (localX < -64 || localY < -64 || localX > Width + 64 || localY > Height + 64) return;

        NativeMethods.DrawIconEx(_memoryDc, localX, localY, ci.hCursor, 0, 0, 0, IntPtr.Zero, NativeMethods.DI_NORMAL);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_dibSection != IntPtr.Zero) NativeMethods.DeleteObject(_dibSection);
        if (_memoryDc != IntPtr.Zero) NativeMethods.DeleteDC(_memoryDc);
        if (_screenDc != IntPtr.Zero) NativeMethods.ReleaseDC(IntPtr.Zero, _screenDc);
    }
}
