namespace TabScreen.Core.Capture;

/// <summary>Describes one physical display that can be captured.</summary>
public sealed record MonitorInfo(int Index, string DeviceName, int X, int Y, int Width, int Height, bool IsPrimary)
{
    public string DisplayLabel => $"{DeviceName}  {Width}×{Height}{(IsPrimary ? "  (primary)" : string.Empty)}";
}
