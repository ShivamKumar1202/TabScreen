using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using TabScreen.Core.Capture;
using TabScreen.Core.Input;
using TabScreen.Core.Protocol;
using TabScreen.Core.Session;

namespace TabScreen.Host;

public partial class MainWindow : Window
{
    private readonly DispatcherTimer _uiTimer;
    private StreamingServer? _server;
    private SendInputSink? _inputSink;
    private IReadOnlyList<MonitorInfo> _monitors = Array.Empty<MonitorInfo>();

    public MainWindow()
    {
        InitializeComponent();

        // Sensible defaults: balanced resolution and 30 fps.
        ResolutionCombo.SelectedIndex = 1;
        FpsCombo.SelectedIndex = 2;
        BackendCombo.SelectedIndex = 0;

        LoadMonitors();

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _uiTimer.Tick += (_, _) => RefreshLiveState();
        _uiTimer.Start();

        UpdateAddresses();
        Closing += async (_, _) => await ShutdownAsync();
    }

    private void LoadMonitors()
    {
        _monitors = MonitorEnumerator.GetMonitors();
        MonitorCombo.ItemsSource = _monitors;
        MonitorCombo.DisplayMemberPath = nameof(MonitorInfo.DisplayLabel);
        int primary = 0;
        for (int i = 0; i < _monitors.Count; i++)
        {
            if (_monitors[i].IsPrimary) { primary = i; break; }
        }
        if (_monitors.Count > 0) MonitorCombo.SelectedIndex = primary;
    }

    private async void OnStartStopClick(object sender, RoutedEventArgs e)
    {
        if (_server is not null)
        {
            await StopServerAsync();
            return;
        }

        await StartServerAsync();
    }

    private async Task StartServerAsync()
    {
        try
        {
            if (_monitors.Count == 0)
            {
                ShowError("No displays were detected. Cannot capture.");
                return;
            }

            var monitor = MonitorCombo.SelectedItem as MonitorInfo ?? _monitors[0];
            int port = ParseInt(PortBox.Text, Wire.DefaultPort);
            int streamWidth = SelectedTag(ResolutionCombo, 1600);
            int fps = SelectedTag(FpsCombo, 30);
            var backend = ParseBackend(BackendCombo);
            int quality = (int)QualitySlider.Value;

            if (streamWidth == 0) streamWidth = monitor.Width; // native

            var settings = new HostSettings
            {
                Port = port,
                Monitor = monitor,
                CaptureBackend = backend,
                TargetFps = fps,
                StreamWidth = streamWidth,
                JpegQuality = quality,
                ForwardInput = ForwardInputCheck.IsChecked == true,
            };

            _inputSink = settings.ForwardInput
                ? new SendInputSink(new InputMapping(monitor.X, monitor.Y, monitor.Width, monitor.Height, monitor.Width, monitor.Height))
                : null;

            _server = new StreamingServer(settings, _inputSink);
            _server.StatusChanged += OnServerStatus;
            _server.ClientConnected += OnClientConnected;
            _server.ClientDisconnected += OnClientDisconnected;
            _server.Start();

            StartButton.Content = "Stop streaming";
            PauseButton.IsEnabled = true;
            SetControlsEnabled(false);
            BackendValue.Text = _server.BackendName;
            ResolutionValue.Text = $"Streaming {_server.OutputWidth}×{_server.OutputHeight} from {monitor.DeviceName} ({monitor.Width}×{monitor.Height}) at up to {fps} fps.";
            UpdateAddresses();
        }
        catch (Exception ex)
        {
            await StopServerAsync();
            ShowError($"Could not start streaming: {ex.Message}");
        }
    }

    private async Task StopServerAsync()
    {
        if (_server is not null)
        {
            _server.StatusChanged -= OnServerStatus;
            _server.ClientConnected -= OnClientConnected;
            _server.ClientDisconnected -= OnClientDisconnected;
            try { await _server.StopAsync(); } catch { /* ignore shutdown errors */ }
            await _server.DisposeAsync();
            _server = null;
        }

        _inputSink?.Dispose();
        _inputSink = null;

        StartButton.Content = "Start streaming";
        PauseButton.IsEnabled = false;
        PauseButton.Content = "Privacy pause";
        SetControlsEnabled(true);
        BackendValue.Text = "—";
        ResetDiagnostics();
    }

    private void OnPauseClick(object sender, RoutedEventArgs e)
    {
        if (_server is null) return;
        bool paused = PauseButton.Content?.ToString() != "Resume stream";
        _server.SetPaused(paused);
        PauseButton.Content = paused ? "Resume stream" : "Privacy pause";
    }

    private void OnServerStatus(SessionState state, string message)
    {
        Dispatcher.BeginInvoke(() =>
        {
            StatusText.Text = state switch
            {
                SessionState.Streaming => "Streaming",
                SessionState.Paused => "Paused",
                SessionState.Failed => "Error",
                _ => "Idle",
            };
            StatusDetail.Text = message;
            StatusDot.Fill = new SolidColorBrush(state switch
            {
                SessionState.Streaming => Color.FromRgb(0x1D, 0x9E, 0x6B),
                SessionState.Paused => Color.FromRgb(0xB5, 0x73, 0x0B),
                SessionState.Failed => Color.FromRgb(0xC2, 0x39, 0x34),
                _ => Color.FromRgb(0x6B, 0x76, 0x88),
            });
        });
    }

    private void OnClientConnected(string remote)
    {
        Dispatcher.BeginInvoke(() => ClientValue.Text = remote);
    }

    private void OnClientDisconnected(string remote)
    {
        Dispatcher.BeginInvoke(() => ClientValue.Text = "None connected");
    }

    private void RefreshLiveState()
    {
        if (_server is null) return;
        var m = _server.Metrics;
        FpsValue.Text = $"{m.CurrentFps} fps";
        BitrateValue.Text = $"{m.CurrentKbps} kbps";
        RttValue.Text = m.RoundTripMs > 0 ? $"{m.RoundTripMs} ms" : "—";
        DroppedValue.Text = m.FramesDropped.ToString();
    }

    private void ResetDiagnostics()
    {
        FpsValue.Text = "—";
        BitrateValue.Text = "—";
        RttValue.Text = "—";
        DroppedValue.Text = "—";
        ResolutionValue.Text = "";
    }

    private void UpdateAddresses()
    {
        var addresses = GetLocalIPv4Addresses();
        AddressesValue.Text = addresses.Count == 0
            ? "No network address found"
            : string.Join("\n", addresses.Select(a => $"{a}:{ParseInt(PortBox.Text, Wire.DefaultPort)}"));
    }

    private static List<string> GetLocalIPv4Addresses()
    {
        var result = new List<string>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var addr in nic.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily == AddressFamily.InterNetwork)
                    {
                        var ip = addr.Address.ToString();
                        if (ip.StartsWith("169.254.")) continue; // link-local
                        result.Add(ip);
                    }
                }
            }
        }
        catch { /* best effort */ }
        return result;
    }

    private void SetControlsEnabled(bool enabled)
    {
        MonitorCombo.IsEnabled = enabled;
        ResolutionCombo.IsEnabled = enabled;
        FpsCombo.IsEnabled = enabled;
        BackendCombo.IsEnabled = enabled;
        QualitySlider.IsEnabled = enabled;
        PortBox.IsEnabled = enabled;
        ForwardInputCheck.IsEnabled = enabled;
    }

    private void ShowError(string message)
    {
        StatusText.Text = "Error";
        StatusDetail.Text = message;
        StatusDot.Fill = new SolidColorBrush(Color.FromRgb(0xC2, 0x39, 0x34));
        MessageBox.Show(message, "TabScreen", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private static int ParseInt(string text, int fallback) => int.TryParse(text, out var v) ? v : fallback;

    private static int SelectedTag(ComboBox combo, int fallback)
    {
        if (combo.SelectedItem is ComboBoxItem item && item.Tag is string tag && int.TryParse(tag, out var v))
        {
            return v;
        }
        return fallback;
    }

    private static CaptureBackend ParseBackend(ComboBox combo)
    {
        if (combo.SelectedItem is ComboBoxItem item && item.Tag is string tag
            && Enum.TryParse<CaptureBackend>(tag, out var backend))
        {
            return backend;
        }
        return CaptureBackend.Auto;
    }

    private async Task ShutdownAsync()
    {
        _uiTimer.Stop();
        await StopServerAsync();
    }
}
