using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using MarantzDesktopControl.Models;
using MarantzDesktopControl.Services;

namespace MarantzDesktopControl;

/// <summary>
/// Interaction logic for MainWindow.xaml
/// </summary>
public partial class MainWindow : Window
{
    private readonly DispatcherTimer _pollTimer;
    private readonly DispatcherTimer _knobCommandTimer;
    private readonly DispatcherTimer _knobRefreshTimer;
    private readonly ProfileStore _profileStore;
    private readonly SsdpDiscoveryService _ssdpDiscoveryService;
    private readonly List<ReceiverProfile> _profiles;
    private readonly List<CommandOption> _defaultInputOptions =
    [
        new() { Label = "TV Audio", Code = "TV AUDIO" },
        new() { Label = "Blu-ray", Code = "BD" },
        new() { Label = "CBL/SAT", Code = "SAT/CBL" },
        new() { Label = "Media Player", Code = "MPLAY" },
        new() { Label = "Game", Code = "GAME" },
        new() { Label = "AUX1", Code = "AUX1" },
        new() { Label = "Bluetooth", Code = "BT" },
        new() { Label = "Online Music", Code = "NET" },
        new() { Label = "Tuner", Code = "TUNER" },
        new() { Label = "iPod/USB", Code = "USB/IPOD" },
        new() { Label = "CD", Code = "CD" },
        new() { Label = "Phono", Code = "PHONO" }
    ];
    private MarantzReceiverClient? _client;
    private bool _isBootstrapping;
    private bool _isVolumeKnobDragging;
    private bool _isInputKnobDragging;
    private double _lastVolumeKnobDragAngle;
    private double _lastInputKnobDragAngle;
    private double _volumeKnobAngle;
    private double _inputKnobAngle;
    private double _volumeKnobDragAccumulator;
    private double _inputKnobDragAccumulator;
    private int _pendingVolumeSteps;
    private readonly Queue<CommandOption> _pendingInputCommands = new();
    private bool _knobTickInProgress;
    private bool _isScanningNetwork;
    private int _consecutiveRefreshFailures;
    private int _currentInputIndex = -1;
    private int _pandoraCursorLine;

    private static string FriendlyError(Exception ex) => ex switch
    {
        TaskCanceledException or OperationCanceledException
            => "Receiver did not respond (timed out). Verify the IP address is correct.",
        HttpRequestException httpEx when httpEx.InnerException is System.Net.Sockets.SocketException
            => $"Cannot reach receiver — {httpEx.InnerException.Message}",
        HttpRequestException httpEx when httpEx.InnerException is System.Security.Authentication.AuthenticationException authEx
            => $"SSL/TLS connection failed — {authEx.Message}. Try specifying http://<ip>:8080.",
        HttpRequestException httpEx
            => $"HTTP error — {httpEx.Message}",
        _ => ex.Message
    };

    public MainWindow()
    {
        _isBootstrapping = true;
        _profileStore = new ProfileStore();
        _ssdpDiscoveryService = new SsdpDiscoveryService();
        _profiles = new List<ReceiverProfile>();

        _pollTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _pollTimer.Tick += PollTimer_Tick;

        _knobCommandTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(90)
        };
        _knobCommandTimer.Tick += KnobCommandTimer_Tick;

        _knobRefreshTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(420)
        };
        _knobRefreshTimer.Tick += KnobRefreshTimer_Tick;

        InitializeComponent();

        if (AutoRefreshToggle.IsChecked == true)
        {
            _pollTimer.Start();
        }

        UpdateKnobVisuals(animate: false);
        Loaded += MainWindow_Loaded;
        _isBootstrapping = false;
    }

    private async void KnobCommandTimer_Tick(object? sender, EventArgs e)
    {
        if (_knobTickInProgress)
        {
            return;
        }

        if (_pendingVolumeSteps == 0 && _pendingInputCommands.Count == 0)
        {
            _knobCommandTimer.Stop();
            return;
        }

        _knobTickInProgress = true;
        try
        {
            if (_pendingVolumeSteps != 0)
            {
                int direction = Math.Sign(_pendingVolumeSteps);
                _pendingVolumeSteps -= direction;
                await StepVolumeKnobAsync(direction);
            }

            if (_pendingInputCommands.Count > 0)
            {
                CommandOption command = _pendingInputCommands.Dequeue();
                await SendMainCommandNoRefreshAsync($"PutZone_InputFunction/{command.Code}", $"Source set to {command.Label}.");
            }
        }
        finally
        {
            _knobTickInProgress = false;
        }
    }

    private async void KnobRefreshTimer_Tick(object? sender, EventArgs e)
    {
        if (_pendingVolumeSteps != 0 || _pendingInputCommands.Count != 0)
        {
            return;
        }

        _knobRefreshTimer.Stop();
        await RefreshStatusAsync(showSuccessMessage: false);
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        await InitializeLicenseAsync();
        await LoadProfilesAsync();
    }

    private async Task InitializeLicenseAsync()
    {
        await App.License.InitializeAsync();
        UpdateTrialBanner();
    }

    private void UpdateTrialBanner()
    {
        if (!App.License.IsTrial)
        {
            TrialBanner.Visibility = Visibility.Collapsed;
            return;
        }

        TrialBanner.Visibility = Visibility.Visible;
        TrialBannerText.Text = App.License.TrialRemainingDays > 0
            ? $"You are using a free trial — {App.License.TrialRemainingDays} day(s) remaining."
            : "You are using a free trial.";
    }

    private async void BuyButton_Click(object sender, RoutedEventArgs e)
    {
        BuyButton.IsEnabled = false;
        try
        {
            await App.License.PromptPurchaseAsync();
            UpdateTrialBanner();

            if (!App.License.IsTrial)
            {
                LastStatusText.Text = "Thank you for purchasing!";
            }
        }
        finally
        {
            BuyButton.IsEnabled = true;
        }
    }

    private async void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _client?.Dispose();
            _client = new MarantzReceiverClient(ReceiverIpTextBox.Text.Trim());
            LastStatusText.Text = "Connected. Loading status...";
            await RefreshStatusAsync();
            await DiscoverOptionsAsync();
        }
        catch (Exception ex)
        {
            LastStatusText.Text = $"Connect failed: {FriendlyError(ex)}";
        }
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        await RefreshStatusAsync();
    }

    private async void DiscoverButton_Click(object sender, RoutedEventArgs e)
    {
        await DiscoverOptionsAsync();
    }

    private async void ScanNetworkButton_Click(object sender, RoutedEventArgs e)
    {
        _isScanningNetwork = true;
        _pollTimer.Stop();
        try
        {
            ScanNetworkButton.IsEnabled = false;
            var progress = new Progress<string>(message => LastStatusText.Text = message);

            IReadOnlyList<DiscoveredReceiver> receivers = await _ssdpDiscoveryService.DiscoverMarantzReceiversAsync(
                TimeSpan.FromSeconds(8), progress);

            DiscoveredReceiverComboBox.ItemsSource = receivers;

            if (receivers.Count == 0)
            {
                LastStatusText.Text = "No Marantz/Denon receivers found. Ensure the receiver is powered on and connected to the same network.";
                return;
            }

            DiscoveredReceiverComboBox.SelectedIndex = 0;

            if (receivers.Count == 1)
            {
                await ApplyDiscoveredReceiverAsync(receivers[0]);
            }
            else
            {
                LastStatusText.Text = $"Found {receivers.Count} receiver(s). Select one and click 'Use Selected' to connect.";
            }
        }
        catch (Exception ex)
        {
            LastStatusText.Text = $"Network scan failed: {FriendlyError(ex)}";
        }
        finally
        {
            ScanNetworkButton.IsEnabled = true;
            _isScanningNetwork = false;
            if (AutoRefreshToggle.IsChecked == true)
            {
                _pollTimer.Start();
            }
        }
    }

    private async void UseDiscoveredReceiverButton_Click(object sender, RoutedEventArgs e)
    {
        if (DiscoveredReceiverComboBox.SelectedItem is not DiscoveredReceiver receiver)
        {
            LastStatusText.Text = "Select a discovered receiver first.";
            return;
        }

        await ApplyDiscoveredReceiverAsync(receiver);
    }

    private async Task ApplyDiscoveredReceiverAsync(DiscoveredReceiver receiver)
    {
        ReceiverIpTextBox.Text = receiver.IpAddress;
        LastStatusText.Text = $"Connecting to {receiver.DisplayName}...";

        try
        {
            _client?.Dispose();
            _client = new MarantzReceiverClient(receiver.IpAddress);
            _consecutiveRefreshFailures = 0;
            await RefreshStatusAsync();
            await DiscoverOptionsAsync();
        }
        catch (Exception ex)
        {
            LastStatusText.Text = $"Connect failed: {FriendlyError(ex)}";
        }
    }

    private void AutoRefreshToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_isBootstrapping)
        {
            return;
        }

        if (AutoRefreshToggle.IsChecked == true)
        {
            _pollTimer.Start();
            return;
        }

        _pollTimer.Stop();
    }

    private async void PollTimer_Tick(object? sender, EventArgs e)
    {
        if (AutoRefreshToggle.IsChecked != true || _isScanningNetwork)
        {
            return;
        }

        await RefreshStatusAsync(showSuccessMessage: false);
    }

    private async Task RefreshStatusAsync(bool showSuccessMessage = true)
    {
        if (_client is null)
        {
            LastStatusText.Text = "Enter receiver IP and click Connect.";
            return;
        }

        try
        {
            MainZoneStatus main = await _client.GetZoneStatusAsync(MainZoneNameTextBox.Text.Trim());

            MainZoneStatus zone2;
            try
            {
                zone2 = await _client.GetZoneStatusAsync(Zone2NameTextBox.Text.Trim());
            }
            catch
            {
                zone2 = new MainZoneStatus
                {
                    ZoneName = Zone2NameTextBox.Text.Trim(),
                    ZonePower = "N/A",
                    InputSource = "--",
                    Volume = "--",
                    MuteState = "--"
                };
            }

            NetAudioStatus net;
            try
            {
                net = await _client.GetNetAudioStatusAsync();
            }
            catch
            {
                net = new NetAudioStatus { NowPlaying = string.Empty };
            }

            RenderStatus(main, zone2, net);
            _consecutiveRefreshFailures = 0;

            if (showSuccessMessage)
            {
                LastStatusText.Text = "Status updated.";
            }
        }
        catch (Exception ex)
        {
            _consecutiveRefreshFailures++;
            if (_consecutiveRefreshFailures <= 2)
            {
                LastStatusText.Text = $"Refresh failed: {FriendlyError(ex)}";
            }
        }
    }

    private void RenderStatus(MainZoneStatus main, MainZoneStatus zone2, NetAudioStatus net)
    {
        ZoneText.Text = string.IsNullOrWhiteSpace(main.ZoneName) ? "MAIN ZONE" : main.ZoneName;
        PowerText.Text = main.ZonePower;
        InputText.Text = main.InputSource;
        VolumeText.Text = $"{main.Volume} | Mute: {main.MuteState}";
        Zone2StatusText.Text = $"{zone2.ZoneName} | {zone2.ZonePower} | {zone2.InputSource} | Vol {zone2.Volume} | Mute: {zone2.MuteState}";
        NowPlayingText.Text = string.IsNullOrWhiteSpace(net.NowPlaying)
            ? "No active stream"
            : net.NowPlaying;

        UpdatePowerButtonAppearance(main.ZonePower);
        SyncInputKnobToStatus(main.InputSource);
        SyncVolumeKnobToStatus(main.Volume);
        UpdateKnobVisuals(animate: true);
    }

    private static void AnimateKnobAngle(RotateTransform? transform, double angle, bool animate)
    {
        if (transform is null)
        {
            return;
        }

        if (!animate)
        {
            transform.Angle = angle;
            return;
        }

        var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
        var animation = new DoubleAnimation
        {
            To = angle,
            Duration = TimeSpan.FromMilliseconds(95),
            EasingFunction = easing
        };
        transform.BeginAnimation(RotateTransform.AngleProperty, animation);
    }

    private void UpdateKnobVisuals(bool animate)
    {
        AnimateKnobAngle(InputKnobRotate, _inputKnobAngle, animate);
        AnimateKnobAngle(InputKnobIndicatorRotate, _inputKnobAngle, animate);
        AnimateKnobAngle(VolumeKnobRotate, _volumeKnobAngle, animate);
        AnimateKnobAngle(VolumeKnobIndicatorRotate, _volumeKnobAngle, animate);
    }

    private static string NormalizeSourceName(string value)
    {
        return new string(value
            .ToUpperInvariant()
            .Where(char.IsLetterOrDigit)
            .ToArray());
    }

    private int FindInputIndex(string sourceName)
    {
        if (string.IsNullOrWhiteSpace(sourceName))
        {
            return -1;
        }

        string normalized = NormalizeSourceName(sourceName);
        List<CommandOption> options = GetInputOptions();

        for (int i = 0; i < options.Count; i++)
        {
            string code = NormalizeSourceName(options[i].Code ?? string.Empty);
            string label = NormalizeSourceName(options[i].Label ?? string.Empty);

            if (normalized == code || normalized == label || normalized.Contains(code) || normalized.Contains(label))
            {
                return i;
            }
        }

        return -1;
    }

    private List<CommandOption> GetInputOptions()
    {
        if (DiscoveredSourceComboBox.ItemsSource is IEnumerable<CommandOption> discovered)
        {
            List<CommandOption> values = discovered
                .Where(s => !string.IsNullOrWhiteSpace(s.Code))
                .ToList();

            if (values.Count > 0)
            {
                return values;
            }
        }

        return _defaultInputOptions;
    }

    private static double MapInputIndexToAngle(int index, int count)
    {
        if (count <= 1)
        {
            return 0;
        }

        double ratio = (double)index / (count - 1);
        return -140 + (ratio * 280);
    }

    private void SyncInputKnobToStatus(string inputSource)
    {
        int index = FindInputIndex(inputSource);
        List<CommandOption> options = GetInputOptions();

        if (index >= 0)
        {
            _currentInputIndex = index;
            _inputKnobAngle = MapInputIndexToAngle(index, options.Count);
        }
    }

    private void SyncVolumeKnobToStatus(string volume)
    {
        if (!double.TryParse(volume, out double numericVolume))
        {
            return;
        }

        double clamped = Math.Clamp(numericVolume, -80, 18);
        double ratio = (clamped + 80) / 98;
        _volumeKnobAngle = -140 + (ratio * 280);
    }

    private static double GetKnobAngle(Point point, FrameworkElement element)
    {
        double centerX = element.ActualWidth / 2.0;
        double centerY = element.ActualHeight / 2.0;
        return Math.Atan2(point.Y - centerY, point.X - centerX) * 180.0 / Math.PI;
    }

    private static double NormalizeAngleDelta(double delta)
    {
        while (delta > 180)
        {
            delta -= 360;
        }

        while (delta < -180)
        {
            delta += 360;
        }

        return delta;
    }

    private void ScheduleKnobRefresh()
    {
        _knobRefreshTimer.Stop();
        _knobRefreshTimer.Start();
    }

    private async Task SendMainCommandNoRefreshAsync(string command, string successMessage)
    {
        if (_client is null)
        {
            LastStatusText.Text = "Connect first.";
            return;
        }

        try
        {
            await _client.SendZoneCommandAsync(MainZoneNameTextBox.Text.Trim(), command);
            LastStatusText.Text = successMessage;
            ScheduleKnobRefresh();
        }
        catch (Exception ex)
        {
            LastStatusText.Text = $"Command failed: {ex.Message}";
        }
    }

    private void QueueVolumeStep(int direction)
    {
        if (direction == 0)
        {
            return;
        }

        _pendingVolumeSteps = Math.Clamp(_pendingVolumeSteps + direction, -64, 64);
        _volumeKnobAngle = Math.Clamp(_volumeKnobAngle + (direction * 8), -150, 150);
        UpdateKnobVisuals(animate: true);

        if (!_knobCommandTimer.IsEnabled)
        {
            _knobCommandTimer.Start();
        }
    }

    private void QueueInputStep(int direction)
    {
        if (direction == 0)
        {
            return;
        }

        List<CommandOption> options = GetInputOptions();
        if (options.Count == 0)
        {
            return;
        }

        if (_currentInputIndex < 0 || _currentInputIndex >= options.Count)
        {
            _currentInputIndex = FindInputIndex(InputText.Text);
            if (_currentInputIndex < 0)
            {
                _currentInputIndex = 0;
            }
        }

        int next = (_currentInputIndex + direction + options.Count) % options.Count;
        CommandOption selected = options[next];
        _currentInputIndex = next;
        _inputKnobAngle = MapInputIndexToAngle(next, options.Count);
        _pendingInputCommands.Enqueue(selected);
        UpdateKnobVisuals(animate: true);

        if (!_knobCommandTimer.IsEnabled)
        {
            _knobCommandTimer.Start();
        }
    }

    private async Task StepVolumeKnobAsync(int direction)
    {
        if (direction == 0)
        {
            return;
        }

        await SendMainCommandNoRefreshAsync(direction > 0 ? "PutMasterVolumeBtn/>" : "PutMasterVolumeBtn/<",
            direction > 0 ? "Volume up sent." : "Volume down sent.");
    }

    private void VolumeKnob_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        QueueVolumeStep(e.Delta >= 0 ? 1 : -1);
    }

    private void VolumeKnob_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _isVolumeKnobDragging = true;
        _lastVolumeKnobDragAngle = GetKnobAngle(e.GetPosition(VolumeKnobHitArea), VolumeKnobHitArea);
        _volumeKnobDragAccumulator = 0.0;
        VolumeKnobHitArea.CaptureMouse();
    }

    private void VolumeKnob_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isVolumeKnobDragging)
        {
            return;
        }

        double currentAngle = GetKnobAngle(e.GetPosition(VolumeKnobHitArea), VolumeKnobHitArea);
        double delta = NormalizeAngleDelta(currentAngle - _lastVolumeKnobDragAngle);
        _lastVolumeKnobDragAngle = currentAngle;
        _volumeKnobDragAccumulator += delta;

        const double stepThreshold = 11.0;
        while (Math.Abs(_volumeKnobDragAccumulator) >= stepThreshold)
        {
            int direction = Math.Sign(_volumeKnobDragAccumulator);
            _volumeKnobDragAccumulator -= direction * stepThreshold;
            QueueVolumeStep(direction);
        }
    }

    private void VolumeKnob_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _isVolumeKnobDragging = false;
        VolumeKnobHitArea.ReleaseMouseCapture();
    }

    private void VolumeKnob_MouseLeave(object sender, MouseEventArgs e)
    {
        if (!_isVolumeKnobDragging)
        {
            return;
        }

        _isVolumeKnobDragging = false;
        VolumeKnobHitArea.ReleaseMouseCapture();
    }

    private void InputKnob_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        QueueInputStep(e.Delta >= 0 ? 1 : -1);
    }

    private void InputKnob_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _isInputKnobDragging = true;
        _lastInputKnobDragAngle = GetKnobAngle(e.GetPosition(InputKnobHitArea), InputKnobHitArea);
        _inputKnobDragAccumulator = 0.0;
        InputKnobHitArea.CaptureMouse();
    }

    private void InputKnob_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isInputKnobDragging)
        {
            return;
        }

        double currentAngle = GetKnobAngle(e.GetPosition(InputKnobHitArea), InputKnobHitArea);
        double delta = NormalizeAngleDelta(currentAngle - _lastInputKnobDragAngle);
        _lastInputKnobDragAngle = currentAngle;
        _inputKnobDragAccumulator += delta;

        const double stepThreshold = 14.0;
        while (Math.Abs(_inputKnobDragAccumulator) >= stepThreshold)
        {
            int direction = Math.Sign(_inputKnobDragAccumulator);
            _inputKnobDragAccumulator -= direction * stepThreshold;
            QueueInputStep(direction);
        }
    }

    private void InputKnob_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _isInputKnobDragging = false;
        InputKnobHitArea.ReleaseMouseCapture();
    }

    private void InputKnob_MouseLeave(object sender, MouseEventArgs e)
    {
        if (!_isInputKnobDragging)
        {
            return;
        }

        _isInputKnobDragging = false;
        InputKnobHitArea.ReleaseMouseCapture();
    }

    private async Task DiscoverOptionsAsync()
    {
        if (_client is null)
        {
            return;
        }

        try
        {
            IReadOnlyList<CommandOption> sources = await _client.GetDiscoveredSourcesAsync(MainZoneNameTextBox.Text.Trim());
            DiscoveredSourceComboBox.ItemsSource = sources;
            if (sources.Count > 0)
            {
                DiscoveredSourceComboBox.SelectedIndex = 0;
            }

            SyncInputKnobToStatus(InputText.Text);
            UpdateKnobVisuals(animate: true);

            try
            {
                IReadOnlyList<CommandOption> presets = await _client.GetNetworkPresetOptionsAsync();
                DiscoveredPresetComboBox.ItemsSource = presets;
                if (presets.Count > 0)
                {
                    DiscoveredPresetComboBox.SelectedIndex = 0;
                }
            }
            catch
            {
                // Newer HEOS-based receivers do not expose legacy formNetAudio_StatusXml.xml.
                DiscoveredPresetComboBox.ItemsSource = Array.Empty<CommandOption>();
            }

            LastStatusText.Text = "Discovery complete.";
        }
        catch (Exception ex)
        {
            LastStatusText.Text = $"Discovery failed: {FriendlyError(ex)}";
        }
    }

    private async Task ExecuteMainCommandAsync(string command, string successMessage)
    {
        if (_client is null)
        {
            LastStatusText.Text = "Connect first.";
            return;
        }

        try
        {
            await _client.SendZoneCommandAsync(MainZoneNameTextBox.Text.Trim(), command);
            LastStatusText.Text = successMessage;
            await RefreshStatusAsync(showSuccessMessage: false);
        }
        catch (Exception ex)
        {
            LastStatusText.Text = $"Command failed: {FriendlyError(ex)}";
        }
    }

    private async Task ExecuteNetCommandAsync(string command, string successMessage)
    {
        if (_client is null)
        {
            LastStatusText.Text = "Connect first.";
            return;
        }

        try
        {
            await _client.SendNetAudioCommandAsync(command);
            LastStatusText.Text = successMessage;
            await RefreshStatusAsync(showSuccessMessage: false);
        }
        catch (Exception ex)
        {
            LastStatusText.Text = $"Net command failed: {FriendlyError(ex)}";
        }
    }

    private async Task ExecuteZone2CommandAsync(string command, string successMessage)
    {
        if (_client is null)
        {
            LastStatusText.Text = "Connect first.";
            return;
        }

        try
        {
            await _client.SendZoneCommandAsync(Zone2NameTextBox.Text.Trim(), command);
            LastStatusText.Text = successMessage;
            await RefreshStatusAsync(showSuccessMessage: false);
        }
        catch (Exception ex)
        {
            LastStatusText.Text = $"Zone2 command failed: {FriendlyError(ex)}";
        }
    }

    private async void PowerToggleButton_Click(object sender, RoutedEventArgs e)
    {
        bool isOn = string.Equals(PowerText.Text, "ON", StringComparison.OrdinalIgnoreCase);
        await ExecuteMainCommandAsync(
            isOn ? "PutZone_OnOff/OFF" : "PutZone_OnOff/ON",
            isOn ? "Power off sent." : "Power on sent.");
    }

    private async void PowerOnButton_Click(object sender, RoutedEventArgs e) =>
        await ExecuteMainCommandAsync("PutZone_OnOff/ON", "Power on sent.");

    private async void PowerOffButton_Click(object sender, RoutedEventArgs e) =>
        await ExecuteMainCommandAsync("PutZone_OnOff/OFF", "Power off sent.");

    private void UpdatePowerButtonAppearance(string zonePower)
    {
        bool isOn = string.Equals(zonePower, "ON", StringComparison.OrdinalIgnoreCase);

        if (isOn)
        {
            PowerButton.Background = new SolidColorBrush(Color.FromRgb(0x2A, 0x5C, 0x3A));
            PowerButton.BorderBrush = new SolidColorBrush(Color.FromRgb(0x4C, 0xAF, 0x50));
            PowerButton.Foreground = new SolidColorBrush(Color.FromRgb(0x8B, 0xE0, 0x8B));
        }
        else
        {
            PowerButton.Background = new SolidColorBrush(Color.FromRgb(0x5C, 0x2A, 0x2A));
            PowerButton.BorderBrush = new SolidColorBrush(Color.FromRgb(0xAF, 0x4C, 0x4C));
            PowerButton.Foreground = new SolidColorBrush(Color.FromRgb(0xE0, 0x8B, 0x8B));
        }
    }

    private async void MuteButton_Click(object sender, RoutedEventArgs e) =>
        await ExecuteMainCommandAsync("PutVolumeMute/TOGGLE", "Mute toggled.");

    private async void VolDownButton_Click(object sender, RoutedEventArgs e) =>
        await ExecuteMainCommandAsync("PutMasterVolumeBtn/<", "Volume down sent.");

    private async void VolUpButton_Click(object sender, RoutedEventArgs e) =>
        await ExecuteMainCommandAsync("PutMasterVolumeBtn/>", "Volume up sent.");

    private async void SurroundButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string mode)
        {
            return;
        }

        await ExecuteMainCommandAsync($"PutSurroundMode/{mode}", $"Surround set to {mode}.");
    }

    private async void QuickSelectButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string slot)
        {
            return;
        }

        await ExecuteMainCommandAsync($"PutUserMode/Quick{slot}", $"Quick select {slot} sent.");
    }

    private async void EcoButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string eco)
        {
            return;
        }

        await ExecuteMainCommandAsync($"PutECOMode/{eco}", $"Eco mode set to {eco}.");
    }

    private async void SleepButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string timer)
        {
            return;
        }

        await ExecuteMainCommandAsync($"PutSleepTimer/{timer}", $"Sleep timer set to {timer}.");
    }

    private async void SourceButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string source)
        {
            return;
        }

        await ExecuteMainCommandAsync($"PutZone_InputFunction/{source}", $"Source set to {source}.");
    }

    private async void ApplyDiscoveredMainSource_Click(object sender, RoutedEventArgs e)
    {
        if (DiscoveredSourceComboBox.SelectedItem is not CommandOption source)
        {
            return;
        }

        await ExecuteMainCommandAsync($"PutZone_InputFunction/{source.Code}", $"Main source set to {source.Label}.");
    }

    private async void ApplyDiscoveredZone2Source_Click(object sender, RoutedEventArgs e)
    {
        if (DiscoveredSourceComboBox.SelectedItem is not CommandOption source)
        {
            return;
        }

        await ExecuteZone2CommandAsync($"PutZone_InputFunction/{source.Code}", $"Zone2 source set to {source.Label}.");
    }

    private async void ApplyDiscoveredPreset_Click(object sender, RoutedEventArgs e)
    {
        if (DiscoveredPresetComboBox.SelectedItem is not CommandOption preset)
        {
            return;
        }

        await ExecuteNetCommandAsync($"PutNetAudioCommand/{preset.Code}", $"Opened preset {preset.Label}.");
    }

    private async void AllZoneStereoOn_Click(object sender, RoutedEventArgs e) =>
        await ExecuteMainCommandAsync("PutZone_AllZoneStereo/ON", "All Zone Stereo ON sent.");

    private async void AllZoneStereoOff_Click(object sender, RoutedEventArgs e) =>
        await ExecuteMainCommandAsync("PutZone_AllZoneStereo/OFF", "All Zone Stereo OFF sent.");

    private async void OpenNetButton_Click(object sender, RoutedEventArgs e) =>
        await ExecuteMainCommandAsync("PutZone_InputFunction/NET", "Online Music source selected.");

    private async void NetTopButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string top)
        {
            return;
        }

        await ExecuteNetCommandAsync($"PutNetAudioCommand/{top}", $"Net top command {top} sent.");
    }

    private async void NetCommandButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string action)
        {
            return;
        }

        await ExecuteNetCommandAsync($"PutNetAudioCommand/{action}", $"Net command {action} sent.");
    }

    private async void Zone2OnButton_Click(object sender, RoutedEventArgs e) =>
        await ExecuteZone2CommandAsync("PutZone_OnOff/ON", "Zone2 on sent.");

    private async void Zone2OffButton_Click(object sender, RoutedEventArgs e) =>
        await ExecuteZone2CommandAsync("PutZone_OnOff/OFF", "Zone2 off sent.");

    private async void Zone2MuteButton_Click(object sender, RoutedEventArgs e) =>
        await ExecuteZone2CommandAsync("PutVolumeMute/TOGGLE", "Zone2 mute toggled.");

    private async void Zone2VolDownButton_Click(object sender, RoutedEventArgs e) =>
        await ExecuteZone2CommandAsync("PutMasterVolumeBtn/<", "Zone2 volume down sent.");

    private async void Zone2VolUpButton_Click(object sender, RoutedEventArgs e) =>
        await ExecuteZone2CommandAsync("PutMasterVolumeBtn/>", "Zone2 volume up sent.");

    private async void Zone2QuickSelectButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string slot)
        {
            return;
        }

        await ExecuteZone2CommandAsync($"PutUserMode/Quick{slot}", $"Zone2 quick select {slot} sent.");
    }

    private async void Zone2SleepButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string timer)
        {
            return;
        }

        await ExecuteZone2CommandAsync($"PutSleepTimer/{timer}", $"Zone2 sleep timer set to {timer}.");
    }

    private async void ProfileComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isBootstrapping)
        {
            return;
        }

        if (ProfileComboBox.SelectedItem is not ReceiverProfile profile)
        {
            return;
        }

        ReceiverIpTextBox.Text = profile.IpAddress;
        MainZoneNameTextBox.Text = profile.MainZoneName;
        Zone2NameTextBox.Text = profile.Zone2Name;
        await ConnectAndSyncAsync();
    }

    private async void NewProfileButton_Click(object sender, RoutedEventArgs e)
    {
        var setup = new ProfileSetupWindow
        {
            Owner = this
        };

        bool? result = setup.ShowDialog();
        if (result != true || setup.Result is null)
        {
            return;
        }

        _profiles.Add(setup.Result);
        await _profileStore.SaveProfilesAsync(_profiles);
        await LoadProfilesAsync(selectName: setup.Result.Name);
    }

    private async void SaveProfileButton_Click(object sender, RoutedEventArgs e)
    {
        string profileName = ProfileComboBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(profileName))
        {
            LastStatusText.Text = "Profile name is required.";
            return;
        }

        ReceiverProfile profile = _profiles.FirstOrDefault(p => string.Equals(p.Name, profileName, StringComparison.OrdinalIgnoreCase))
            ?? new ReceiverProfile { Name = profileName };

        profile.IpAddress = ReceiverIpTextBox.Text.Trim();
        profile.MainZoneName = MainZoneNameTextBox.Text.Trim();
        profile.Zone2Name = Zone2NameTextBox.Text.Trim();

        if (_profiles.All(p => !string.Equals(p.Name, profile.Name, StringComparison.OrdinalIgnoreCase)))
        {
            _profiles.Add(profile);
        }

        await _profileStore.SaveProfilesAsync(_profiles);
        await LoadProfilesAsync(selectName: profile.Name);
        LastStatusText.Text = "Profile saved.";
    }

    private async void DeleteProfileButton_Click(object sender, RoutedEventArgs e)
    {
        if (ProfileComboBox.SelectedItem is not ReceiverProfile profile)
        {
            LastStatusText.Text = "Select a profile to delete.";
            return;
        }

        _profiles.RemoveAll(p => string.Equals(p.Name, profile.Name, StringComparison.OrdinalIgnoreCase));
        await _profileStore.SaveProfilesAsync(_profiles);
        await LoadProfilesAsync();
        LastStatusText.Text = "Profile deleted.";
    }

    private async Task LoadProfilesAsync(string? selectName = null)
    {
        _isBootstrapping = true;
        try
        {
            _profiles.Clear();
            _profiles.AddRange(await _profileStore.LoadProfilesAsync());

            if (_profiles.Count == 0)
            {
                var setup = new ProfileSetupWindow
                {
                    Owner = this
                };

                bool? result = setup.ShowDialog();
                if (result == true && setup.Result is not null)
                {
                    _profiles.Add(setup.Result);
                    await _profileStore.SaveProfilesAsync(_profiles);
                }
            }

            ProfileComboBox.ItemsSource = null;
            ProfileComboBox.ItemsSource = _profiles;

            ReceiverProfile? selected = null;
            if (!string.IsNullOrWhiteSpace(selectName))
            {
                selected = _profiles.FirstOrDefault(p => string.Equals(p.Name, selectName, StringComparison.OrdinalIgnoreCase));
            }

            selected ??= _profiles.FirstOrDefault();
            ProfileComboBox.SelectedItem = selected;

            if (selected is not null)
            {
                ReceiverIpTextBox.Text = selected.IpAddress;
                MainZoneNameTextBox.Text = selected.MainZoneName;
                Zone2NameTextBox.Text = selected.Zone2Name;
                await ConnectAndSyncAsync();
            }
        }
        finally
        {
            _isBootstrapping = false;
        }
    }

    private async Task ConnectAndSyncAsync()
    {
        _client?.Dispose();
        _client = new MarantzReceiverClient(ReceiverIpTextBox.Text.Trim());
        await RefreshStatusAsync(showSuccessMessage: false);
        await DiscoverOptionsAsync();
    }

    private async void OpenPandora_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null)
        {
            LastStatusText.Text = "Connect first.";
            return;
        }

        try
        {
            LastStatusText.Text = "Switching to Online Music...";
            await _client.SendZoneCommandAsync(MainZoneNameTextBox.Text.Trim(), "PutZone_InputFunction/NET");
            await Task.Delay(1500);

            LastStatusText.Text = "Selecting Pandora...";
            await _client.SendNetAudioCommandAsync("PutNetAudioCommand/PANDORA");
            await Task.Delay(1000);

            // PANDORA command highlights Pandora in the top-level menu but doesn't enter it.
            // Send CurEnter to open Pandora.
            await _client.SendNetAudioCommandAsync("PutNetAudioCommand/CurEnter");
            LastStatusText.Text = "Entering Pandora... loading stations...";

            // Poll until the receiver enters Pandora (ListLayer changes or NetFunction becomes Pandora).
            bool navigatedBackFromNowPlaying = false;
            for (int attempt = 0; attempt < 15; attempt++)
            {
                await Task.Delay(2000);
                NetAudioMenu menu = await _client.GetNetAudioMenuAsync();

                bool enteredPandora = menu.ListLayer > 0
                    || string.Equals(menu.NetFunction, "Pandora", StringComparison.OrdinalIgnoreCase);

                if (!enteredPandora)
                {
                    LastStatusText.Text = $"Waiting for Pandora to load... ({attempt + 1}/15)";
                    continue;
                }

                // Detect "Now Playing" mode: the receiver auto-plays the last station
                // and shows a playback screen with very few items (typically 1: "Now Playing").
                // We need to navigate back (CurLeft) to reach the station list.
                bool isNowPlaying = menu.TotalLines <= 1
                    || menu.MenuLines.Any(l => l.IndexOf("Now Playing", StringComparison.OrdinalIgnoreCase) >= 0);

                if (isNowPlaying && !navigatedBackFromNowPlaying)
                {
                    navigatedBackFromNowPlaying = true;
                    LastStatusText.Text = "Pandora is playing — navigating to station list...";
                    await _client.SendNetAudioCommandAsync("PutNetAudioCommand/CurLeft");
                    await Task.Delay(2000);
                    continue;
                }

                // We have a real station list (more than just "Now Playing").
                if (menu.MenuLines.Count > 0 && (menu.TotalLines > 1 || navigatedBackFromNowPlaying))
                {
                    _pandoraCursorLine = menu.CursorLine;
                    PandoraStationListBox.ItemsSource = menu.MenuLines;

                    if (menu.CursorLine > 0 && menu.CursorLine <= menu.MenuLines.Count)
                    {
                        PandoraStationListBox.SelectedIndex = menu.CursorLine - 1;
                    }
                    else
                    {
                        PandoraStationListBox.SelectedIndex = 0;
                    }

                    int total = menu.TotalLines > 0 ? menu.TotalLines : menu.MenuLines.Count;
                    LastStatusText.Text = $"Pandora — {total} station(s) loaded.";
                    await RefreshStatusAsync(showSuccessMessage: false);
                    return;
                }

                LastStatusText.Text = $"Waiting for station list... ({attempt + 1}/15)";
            }

            // Fallback: show whatever the menu currently contains.
            await LoadPandoraMenuAsync();
            await RefreshStatusAsync(showSuccessMessage: false);
        }
        catch (Exception ex)
        {
            LastStatusText.Text = $"Open Pandora failed: {FriendlyError(ex)}";
        }
    }

    private async void RefreshPandoraList_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null)
        {
            LastStatusText.Text = "Connect first.";
            return;
        }

        try
        {
            NetAudioMenu menu = await _client.GetNetAudioMenuAsync();

            // If we're on the "Now Playing" screen, navigate back to the station list first.
            bool isNowPlaying = menu.TotalLines <= 1
                || menu.MenuLines.Any(l => l.IndexOf("Now Playing", StringComparison.OrdinalIgnoreCase) >= 0);

            if (isNowPlaying && (menu.ListLayer > 0
                || string.Equals(menu.NetFunction, "Pandora", StringComparison.OrdinalIgnoreCase)))
            {
                LastStatusText.Text = "On Now Playing screen — navigating to station list...";
                await _client.SendNetAudioCommandAsync("PutNetAudioCommand/CurLeft");
                await Task.Delay(2000);
            }

            await LoadPandoraMenuAsync();
        }
        catch (Exception ex)
        {
            LastStatusText.Text = $"Refresh failed: {FriendlyError(ex)}";
        }
    }

    private async void PandoraBack_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null)
        {
            LastStatusText.Text = "Connect first.";
            return;
        }

        try
        {
            await _client.SendNetAudioCommandAsync("PutNetAudioCommand/CurLeft");
            LastStatusText.Text = "Navigating back...";
            await Task.Delay(800);
            await LoadPandoraMenuAsync();
        }
        catch (Exception ex)
        {
            LastStatusText.Text = $"Back failed: {FriendlyError(ex)}";
        }
    }

    private async void PandoraStationListBox_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        await PlaySelectedPandoraStationAsync();
    }

    private async void PlayPandoraStation_Click(object sender, RoutedEventArgs e)
    {
        await PlaySelectedPandoraStationAsync();
    }

    private async Task PlaySelectedPandoraStationAsync()
    {
        if (_client is null)
        {
            LastStatusText.Text = "Connect first.";
            return;
        }

        int selectedIndex = PandoraStationListBox.SelectedIndex;
        if (selectedIndex < 0)
        {
            LastStatusText.Text = "Select a station first.";
            return;
        }

        try
        {
            int targetLine = selectedIndex + 1;
            int delta = targetLine - _pandoraCursorLine;

            if (delta != 0)
            {
                string direction = delta > 0 ? "CurDown" : "CurUp";
                for (int i = 0; i < Math.Abs(delta); i++)
                {
                    await _client.SendNetAudioCommandAsync($"PutNetAudioCommand/{direction}");
                    await Task.Delay(100);
                }
            }

            await _client.SendNetAudioCommandAsync("PutNetAudioCommand/CurEnter");
            string stationName = PandoraStationListBox.SelectedItem?.ToString() ?? "station";
            LastStatusText.Text = $"Playing: {stationName}";
            _pandoraCursorLine = targetLine;
            await Task.Delay(1500);
            await RefreshStatusAsync(showSuccessMessage: false);
        }
        catch (Exception ex)
        {
            LastStatusText.Text = $"Play station failed: {FriendlyError(ex)}";
        }
    }

    private async void PandoraThumbUp_Click(object sender, RoutedEventArgs e) =>
        await ExecuteNetCommandAsync("PutNetAudioCommand/ThumbUp", "Pandora: Thumbs Up sent.");

    private async void PandoraThumbDown_Click(object sender, RoutedEventArgs e) =>
        await ExecuteNetCommandAsync("PutNetAudioCommand/ThumbDown", "Pandora: Thumbs Down sent.");

    private async void PandoraSkip_Click(object sender, RoutedEventArgs e) =>
        await ExecuteNetCommandAsync("PutNetAudioCommand/TrackNext", "Pandora: Skip sent.");

    private async void PandoraPageUp_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null)
        {
            LastStatusText.Text = "Connect first.";
            return;
        }

        try
        {
            await _client.SendNetAudioCommandAsync("PutNetAudioCommand/PageUp");
            await Task.Delay(500);
            await LoadPandoraMenuAsync();
        }
        catch (Exception ex)
        {
            LastStatusText.Text = $"Page up failed: {FriendlyError(ex)}";
        }
    }

    private async void PandoraPageDown_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null)
        {
            LastStatusText.Text = "Connect first.";
            return;
        }

        try
        {
            await _client.SendNetAudioCommandAsync("PutNetAudioCommand/PageDown");
            await Task.Delay(500);
            await LoadPandoraMenuAsync();
        }
        catch (Exception ex)
        {
            LastStatusText.Text = $"Page down failed: {FriendlyError(ex)}";
        }
    }

    private async Task LoadPandoraMenuAsync()
    {
        if (_client is null)
        {
            LastStatusText.Text = "Connect first.";
            return;
        }

        try
        {
            NetAudioMenu menu = await _client.GetNetAudioMenuAsync();
            _pandoraCursorLine = menu.CursorLine;

            PandoraStationListBox.ItemsSource = menu.MenuLines;

            if (menu.MenuLines.Count > 0 && menu.CursorLine > 0 && menu.CursorLine <= menu.MenuLines.Count)
            {
                PandoraStationListBox.SelectedIndex = menu.CursorLine - 1;
            }
            else if (menu.MenuLines.Count > 0)
            {
                PandoraStationListBox.SelectedIndex = 0;
            }

            string funcLabel = string.IsNullOrWhiteSpace(menu.NetFunction) ? "Net Audio" : menu.NetFunction;
            string statusLabel = string.IsNullOrWhiteSpace(menu.PlaybackStatus) ? "" : $" [{menu.PlaybackStatus}]";
            int total = menu.TotalLines > 0 ? menu.TotalLines : menu.MenuLines.Count;

            if (menu.ListLayer == 0 && menu.MenuLines.Count > 0)
            {
                LastStatusText.Text = $"{funcLabel}{statusLabel} — showing top-level menu (not inside Pandora). Try 'Open Pandora' again.";
            }
            else
            {
                LastStatusText.Text = $"{funcLabel}{statusLabel} — {total} item(s), layer {menu.ListLayer}.";
            }
        }
        catch (Exception ex)
        {
            LastStatusText.Text = $"Load menu failed: {FriendlyError(ex)}";
        }
    }
}