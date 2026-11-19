namespace TabScreen.Core.Capture;

/// <summary>Enumerates the physical displays currently attached to the desktop.</summary>
public static class MonitorEnumerator
{
    public static IReadOnlyList<MonitorInfo> GetMonitors()
    {
        var monitors = new List<MonitorInfo>();
        var size = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MONITORINFOEX>();

        NativeMethods.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero,
            (IntPtr hMonitor, IntPtr hdc, ref NativeMethods.RECT rect, IntPtr data) =>
            {
                var info = new NativeMethods.MONITORINFOEX { cbSize = size };
                if (NativeMethods.GetMonitorInfo(hMonitor, ref info))
                {
                    bool primary = (info.dwFlags & NativeMethods.MONITORINFOF_PRIMARY) != 0;
                    monitors.Add(new MonitorInfo(
                        Index: monitors.Count,
                        DeviceName: info.szDevice,
                        X: info.rcMonitor.Left,
                        Y: info.rcMonitor.Top,
                        Width: info.rcMonitor.Width,
                        Height: info.rcMonitor.Height,
                        IsPrimary: primary));
                }
                return true;
            }, IntPtr.Zero);

        return monitors;
    }
}
