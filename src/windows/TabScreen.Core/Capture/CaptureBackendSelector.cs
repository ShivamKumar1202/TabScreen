namespace TabScreen.Core.Capture;

public enum CaptureBackend
{
    Auto,
    Dxgi,
    Gdi,
}

public sealed record CaptureSelection(IScreenCapture Capture, string BackendName, string Detail);

/// <summary>
/// Chooses a capture backend, probing each candidate with a real frame grab.
/// This is the safeguard against the "selected hardware path, got a black screen"
/// failure mode: an unavailable backend is rejected before a session starts, and
/// the next candidate is used instead.
/// </summary>
public static class CaptureBackendSelector
{
    public static CaptureSelection Select(MonitorInfo monitor, CaptureBackend preferred, int targetFps)
    {
        var attempts = new List<string>();

        IEnumerable<CaptureBackend> order = preferred switch
        {
            CaptureBackend.Dxgi => new[] { CaptureBackend.Dxgi, CaptureBackend.Gdi },
            CaptureBackend.Gdi => new[] { CaptureBackend.Gdi, CaptureBackend.Dxgi },
            _ => new[] { CaptureBackend.Dxgi, CaptureBackend.Gdi },
        };

        foreach (var backend in order)
        {
            if (backend == CaptureBackend.Dxgi)
            {
                var dxgi = DxgiScreenCapture.TryCreate(monitor, out var createReason);
                if (dxgi is null)
                {
                    attempts.Add($"DXGI unavailable: {createReason}");
                    continue;
                }

                var probe = dxgi.Probe();
                if (!probe.Available)
                {
                    attempts.Add($"DXGI probe failed: {probe.Detail}");
                    dxgi.Dispose();
                    continue;
                }

                return new CaptureSelection(dxgi, dxgi.Name, string.Join("; ", attempts.Append($"DXGI selected ({probe.Detail})")));
            }

            var gdi = new GdiScreenCapture(monitor, targetFps);
            var gdiProbe = gdi.Probe();
            if (!gdiProbe.Available)
            {
                attempts.Add($"GDI probe failed: {gdiProbe.Detail}");
                gdi.Dispose();
                continue;
            }

            return new CaptureSelection(gdi, gdi.Name, string.Join("; ", attempts.Append($"GDI selected ({gdiProbe.Detail})")));
        }

        throw new InvalidOperationException(
            $"No capture backend could produce frames for {monitor.DeviceName}. Tried: {string.Join(" | ", attempts)}");
    }
}
