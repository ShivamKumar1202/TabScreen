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
    private readonly HostSettingsStore _saved = HostSettingsStore.Load();
    private StreamingServer? _server;
    private SendInputSink? _inputSink;
    private IReadOnlyList<MonitorInfo> _monitors = Array.Empty<MonitorInfo>();

    public MainWindow()
    {
        InitializeComponent();

        ApplySavedSettings();
        LoadMonitors();

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _uiTimer.Tick += (_, _) => RefreshLiveState();
        _uiTimer.Start();

        UpdateAddresses();
        LoopbackOnlyCheck.Checked += (_, _) => UpdateAddresses();
        LoopbackOnlyCheck.Unchecked += (_, _) => UpdateAddresses();

        // Persist on any change so the next launch matches this one exactly.
        foreach (var cb in new[] { ForwardInputCheck, ForwardAudioCheck, LoopbackOnlyCheck, AutoListenCheck })
        {
            cb.Checked += (_, _) => SaveSettings();
            cb.Unchecked += (_, _) => SaveSettings();
        }
        foreach (var combo in new[] { MonitorCombo, ResolutionCombo, FpsCombo, BackendCombo })
        {
            combo.SelectionChanged += (_, _) => { SaveSettings(); UpdateBandwidthHint(); };
        }
        QualitySlider.ValueChanged += (_, _) => { SaveSettings(); UpdateBandwidthHint(); };
        PortBox.TextChanged += (_, _) => SaveSettings();

        Closing += async (_, _) => await ShutdownAsync();

        // Never start streaming just because the app opened: the first session
        // always needs an explicit click. Resume listening only if the option is
        // on AND the user was actually streaming when they closed the app, so a
        // remote tablet can reconnect without a click while a fresh install or a
        // deliberate stop stays stopped.
        if (_saved.AutoListen && _saved.WasStreaming)
        {
            Loaded += async (_, _) => await StartServerAsync();
        }
    }

    private void ApplySavedSettings()
    {
        ForwardInputCheck.IsChecked = _saved.ForwardInput;
        ForwardAudioCheck.IsChecked = _saved.ForwardAudio;
        LoopbackOnlyCheck.IsChecked = _saved.LoopbackOnly;
        AutoListenCheck.IsChecked = _saved.AutoListen;
        QualitySlider.Value = Math.Clamp(_saved.JpegQuality, 30, 90);
        PortBox.Text = _saved.Port.ToString();

        SelectComboByTag(ResolutionCombo, _saved.StreamWidth);
        SelectComboByTag(FpsCombo, _saved.TargetFps);
        SelectComboByTag(BackendCombo, _saved.CaptureBackendName);
    }

    private static void SelectComboByTag(ComboBox combo, int tag)
        => SelectComboByTag(combo, tag.ToString());

    /// <summary>
    /// Applies a profile that a typical Wi-Fi link carries comfortably. Provided
    /// because a setting that looks fine locally can overrun a real link, and a
    /// saturated link is what makes video arrive seconds after the input.
    /// </summary>
    private void OnRecommendedClick(object sender, RoutedEventArgs e)
    {
        SelectComboByTag(ResolutionCombo, 1600);
        SelectComboByTag(FpsCombo, 30);
        QualitySlider.Value = 70;
        UpdateBandwidthHint();
        SaveSettings();
    }

    /// <summary>
    /// Rough, deliberately honest bandwidth estimate so the user can see the
    /// cost of their choices. JPEG at these sizes lands near 0.4 bits per pixel
    /// per frame at quality 70; quality and resolution scale it further.
    /// </summary>
    private void UpdateBandwidthHint()
    {
        if (BandwidthHint is null) return;
        int width = SelectedTag(ResolutionCombo, 1600);
        if (width == 0 && _monitors.Count > 0 && MonitorCombo.SelectedItem is MonitorInfo mi)
            width = mi.Width;
        int fps = SelectedTag(FpsCombo, 30);
        int quality = (int)QualitySlider.Value;
        double height = width * 9.0 / 16.0;

        // Empirical: ~0.35 bit/pixel at q70 for typical desktop content, scaling
        // roughly linearly with quality.
        double bitsPerPixel = 0.35 * (quality / 70.0);
        double mbps = width * height * fps * bitsPerPixel / 1_000_000.0;

        // Achievable fps is limited by JPEG encode time, not by the target.
        // Measured here: 1920x1080 at q85 costs ~29 ms per frame (~33 fps max).
        double megapixels = width * height / 1_000_000.0;
        double encodeMsPerFrame = megapixels * 14.0 * (0.55 + 0.45 * quality / 85.0);
        double fpsCeiling = 1000.0 / Math.Max(1, encodeMsPerFrame);

        var parts = new List<string> { $"{width}×{(int)height} at {fps} fps, q{quality} ≈ {mbps:F1} Mbps" };
        parts.Add(mbps > 8 ? "above what many Wi-Fi links sustain; expect lag" : "comfortable for Wi-Fi");
        bool fpsUnreachable = fps > fpsCeiling * 0.9;
        if (fpsUnreachable)
            parts.Add($"this PC can only encode about {fpsCeiling:F0} fps at this size, so {fps} will not be reached");

        BandwidthHint.Text = string.Join(" — ", parts) + ".";
        BandwidthHint.Foreground = (mbps > 8 || fpsUnreachable)
            ? new SolidColorBrush(Color.FromRgb(0xB5, 0x73, 0x0B))
            : new SolidColorBrush(Color.FromRgb(0x6B, 0x76, 0x88));
    }

    private static void SelectComboByTag(ComboBox combo, string tag)
    {
        foreach (var item in combo.Items)
        {
            if (item is ComboBoxItem ci && string.Equals(ci.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = ci;
                return;
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    private void SaveSettings()
    {
        if (!IsLoaded) return; // avoid persisting half-initialised defaults

        _saved.MonitorDeviceName = (MonitorCombo.SelectedItem as MonitorInfo)?.DeviceName;
        _saved.StreamWidth = SelectedTag(ResolutionCombo, _saved.StreamWidth);
        _saved.TargetFps = SelectedTag(FpsCombo, _saved.TargetFps);
        _saved.CaptureBackendName = (BackendCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Auto";
        _saved.JpegQuality = (int)QualitySlider.Value;
        _saved.Port = ParseInt(PortBox.Text, Wire.DefaultPort);
        _saved.ForwardInput = ForwardInputCheck.IsChecked == true;
        _saved.ForwardAudio = ForwardAudioCheck.IsChecked == true;
        _saved.LoopbackOnly = LoopbackOnlyCheck.IsChecked == true;
        _saved.AutoListen = AutoListenCheck.IsChecked == true;
        _saved.Save();
    }

    private void LoadMonitors()
    {
        _monitors = MonitorEnumerator.GetMonitors();
        MonitorCombo.ItemsSource = _monitors;
        MonitorCombo.DisplayMemberPath = nameof(MonitorInfo.DisplayLabel);

        // Restore the previously chosen monitor, falling back to primary.
        int index = -1;
        if (!string.IsNullOrEmpty(_saved.MonitorDeviceName))
        {
            for (int i = 0; i < _monitors.Count; i++)
            {
                if (string.Equals(_monitors[i].DeviceName, _saved.MonitorDeviceName, StringComparison.OrdinalIgnoreCase))
                {
                    index = i;
                    break;
                }
            }
        }
        if (index < 0)
        {
            index = 0;
            for (int i = 0; i < _monitors.Count; i++)
            {
                if (_monitors[i].IsPrimary) { index = i; break; }
            }
        }
        if (_monitors.Count > 0) MonitorCombo.SelectedIndex = index;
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
                ForwardAudio = ForwardAudioCheck.IsChecked == true,
                ListenOnLoopbackOnly = LoopbackOnlyCheck.IsChecked == true,
            };

            _inputSink = settings.ForwardInput
                ? new SendInputSink(new InputMapping(monitor.X, monitor.Y, monitor.Width, monitor.Height, monitor.Width, monitor.Height))
                : null;
            if (_inputSink is not null)
            {
                _inputSink.InputBlocked += OnInputBlocked;
            }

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

            // Remember that the user actually started streaming, so the next
            // launch can resume listening (never auto-start on a fresh install).
            _saved.WasStreaming = true;
            SaveSettings();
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

        // A deliberate stop means do not resume on next launch.
        if (_saved.WasStreaming)
        {
            _saved.WasStreaming = false;
            SaveSettings();
        }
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

    /// <summary>
    /// Windows refused synthetic input (an elevated window has focus). Show it
    /// inline rather than switching to the "Error" state: the session is still
    /// healthy and the tablet may regain control as soon as that window loses
    /// focus.
    /// </summary>
    private void OnInputBlocked(string reason)
    {
        Dispatcher.BeginInvoke(() =>
        {
            StatusDetail.Text = reason;
            StatusDot.Fill = new SolidColorBrush(Color.FromRgb(0xB5, 0x73, 0x0B));
        });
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

        // Show when quality has been lowered to fit the link, so a softer
        // picture is visibly a deliberate trade rather than a mystery.
        int q = _server.EncoderQuality;
        int baseQ = _server.EncoderBaseQuality;
        QualityValue.Text = (baseQ > 0 && q < baseQ)
            ? $"q{q} (reduced from {baseQ} to fit the link)"
            : (baseQ > 0 ? $"q{q}" : "—");
    }

    private void ResetDiagnostics()
    {
        FpsValue.Text = "—";
        BitrateValue.Text = "—";
        RttValue.Text = "—";
        DroppedValue.Text = "—";
        QualityValue.Text = "—";
        ResolutionValue.Text = "";
    }

    private void UpdateAddresses()
    {
        int port = ParseInt(PortBox.Text, Wire.DefaultPort);

        // In loopback-only mode the LAN addresses are deliberately unreachable,
        // so showing them would send the tablet at a dead end. Point at the
        // tunnel instead.
        if (LoopbackOnlyCheck.IsChecked == true)
        {
            AddressesValue.Text =
                $"127.0.0.1:{port}  (loopback only)\n" +
                "Reachable through the SSH tunnel.\n" +
                "See docs/REMOTE-ACCESS.md.";
            return;
        }

        var candidates = GetLocalIPv4Addresses();
        if (candidates.Count == 0)
        {
            AddressesValue.Text = "No network address found";
            return;
        }

        // Present reachable addresses first and label the rest, so the tablet is
        // not pointed at a VMware/VirtualBox host-only adapter it can never reach.
        var lines = candidates
            .OrderByDescending(a => a.Primary)
            .Select(a => a.Primary
                ? $"{a.Address}:{port}   (use this one)"
                : $"{a.Address}:{port}   ({a.Adapter})");
        AddressesValue.Text = string.Join("\n", lines);
    }

    private readonly record struct AddressCandidate(string Address, bool Primary, string Adapter);

    /// <summary>
    /// Lists usable IPv4 addresses with the real LAN adapter ranked first.
    /// Host-only virtual adapters (VMware, VirtualBox, Hyper-V) are kept but
    /// flagged, because those can never be reached from a tablet on the Wi-Fi
    /// network even though they look like valid addresses.
    /// </summary>
    private static List<AddressCandidate> GetLocalIPv4Addresses()
    {
        var result = new List<AddressCandidate>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                var props = nic.GetIPProperties();
                bool hasGateway = props.GatewayAddresses.Any(g =>
                    g.Address is { } ga &&
                    ga.AddressFamily == AddressFamily.InterNetwork &&
                    !ga.Equals(IPAddress.Any));

                bool isVirtual = IsVirtualAdapter(nic);

                foreach (var addr in props.UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    string ip = addr.Address.ToString();
                    if (ip.StartsWith("169.254.")) continue; // link-local

                    // A default gateway means this adapter is really on a network
                    // the tablet can reach; virtual adapters are never primary.
                    bool primary = hasGateway && !isVirtual;
                    result.Add(new AddressCandidate(ip, primary, nic.Name));
                }
            }
        }
        catch { /* best effort */ }
        return result;
    }

    private static bool IsVirtualAdapter(NetworkInterface nic)
    {
        string text = $"{nic.Name} {nic.Description}";
        string[] markers =
        {
            "VMware", "VirtualBox", "Hyper-V", "vEthernet", "TAP-Windows",
            "Loopback", "Virtual WiFi", "Wi-Fi Direct", "Bluetooth",
        };
        return markers.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase));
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
        ForwardAudioCheck.IsEnabled = enabled;
        LoopbackOnlyCheck.IsEnabled = enabled;
        AutoListenCheck.IsEnabled = enabled;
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
