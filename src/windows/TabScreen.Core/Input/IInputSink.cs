namespace TabScreen.Core.Input;

using TabScreen.Core.Protocol;

/// <summary>
/// Injects tablet input into Windows as mouse/keyboard events.
/// Implementations must tolerate out-of-range coordinates and never throw on
/// user input; a bad touch should be ignored, not crash a session.
/// </summary>
public interface IInputSink
{
    void Handle(in InputEvent inputEvent);

    /// <summary>
    /// Types a Unicode text run from the tablet's soft keyboard. Separate from
    /// <see cref="Handle"/> because text is variable-length and must not be
    /// squeezed into the fixed-size pointer/key event.
    /// </summary>
    void HandleText(string text) { }
}

/// <summary>
/// Configuration describing how normalized tablet coordinates map onto the
/// captured monitor, accounting for the letterbox margins the client draws.
/// </summary>
public sealed record InputMapping(
    int MonitorX,
    int MonitorY,
    int MonitorWidth,
    int MonitorHeight,
    int ImageWidth,
    int ImageHeight,
    int VirtualDesktopLeft = 0,
    int VirtualDesktopTop = 0,
    int VirtualDesktopWidth = 0,
    int VirtualDesktopHeight = 0)
{
    /// <summary>
    /// Maps a normalized (0..65535) tablet coordinate to absolute virtual-desktop
    /// pixel coordinates, ignoring the letterbox bars around the image.
    /// </summary>
    public (int X, int Y) ToDesktop(int normX, int normY)
    {
        double nx = Math.Clamp(normX / 65535.0, 0, 1);
        double ny = Math.Clamp(normY / 65535.0, 0, 1);

        int px = MonitorX + (int)Math.Round(nx * (MonitorWidth - 1));
        int py = MonitorY + (int)Math.Round(ny * (MonitorHeight - 1));
        return (px, py);
    }
}
