using System.IO;
using System.Text.Json;
using TabScreen.Core.Capture;

namespace TabScreen.Host;

/// <summary>
/// Every host option, persisted between launches so the app opens in exactly
/// the state it was left in. Written next to the executable as
/// <c>TabScreen.settings.json</c>.
///
/// Deliberately flat and forgiving: unknown or missing fields fall back to
/// defaults, so an older or hand-edited file never prevents the app starting.
/// </summary>
public sealed class HostSettingsStore
{
    public string? MonitorDeviceName { get; set; }
    public int StreamWidth { get; set; } = 1600;
    public int TargetFps { get; set; } = 30;
    public string CaptureBackendName { get; set; } = "Auto";
    public int JpegQuality { get; set; } = 70;
    public int Port { get; set; } = 1445;
    public bool ForwardInput { get; set; } = true;
    public bool ForwardAudio { get; set; } = true;
    public bool LoopbackOnly { get; set; } = true;
    public bool AutoListen { get; set; }
    /// <summary>
    /// Whether the app was streaming when it closed. Used so the host resumes
    /// listening on next launch only if the user had actually started it; it is
    /// never started for the first time without a click.
    /// </summary>
    public bool WasStreaming { get; set; }

    public CaptureBackend Backend =>
        Enum.TryParse<CaptureBackend>(CaptureBackendName, ignoreCase: true, out var b) ? b : CaptureBackend.Auto;

    private static string PathFor() =>
        Path.Combine(AppContext.BaseDirectory, "TabScreen.settings.json");

    public static HostSettingsStore Load()
    {
        try
        {
            string path = PathFor();
            if (!File.Exists(path)) return new HostSettingsStore();
            string json = File.ReadAllText(path);
            var loaded = JsonSerializer.Deserialize<HostSettingsStore>(json);
            return loaded ?? new HostSettingsStore();
        }
        catch
        {
            // A corrupt settings file must never stop the app opening.
            return new HostSettingsStore();
        }
    }

    public void Save()
    {
        try
        {
            string json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(PathFor(), json);
        }
        catch
        {
            // Persisting settings is best-effort; never surface a failure.
        }
    }
}
