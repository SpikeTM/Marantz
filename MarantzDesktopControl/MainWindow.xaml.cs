using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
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
    private readonly RadioBrowserUpnpService _radioBrowserService = new();
    private readonly RadioFavoritesStore _radioFavoritesStore = new();
    private readonly ReviewPromptService _reviewPromptService = new();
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
    private HeosClient? _heosClient;
    private bool _isBootstrapping;
    private bool _isVolumeKnobDragging;
    private bool _isInputKnobDragging;
    private double _lastVolumeKnobDragAngle;
    private double _lastInputKnobDragAngle;
    private double _volumeKnobAngle;
    private double _inputKnobAngle;
    private double _volumeKnobDragAccumulator;
    private double _inputKnobDragAccumulator;
    private double _currentVolumeDb = -40.0;
    private double? _pendingTargetVolumeDb;
    private const double MinVolumeDb = -80.0;
    private const double MaxSafeVolumeDb = 0.0;
    private const double MaxUpwardJumpDb = 6.0;
    private readonly Queue<CommandOption> _pendingInputCommands = new();
    private bool _knobTickInProgress;
    private bool _isScanningNetwork;
    private bool _isRefreshing;
    private int _refreshGeneration;
    private bool _isStreamingBusy;
    private bool _isSyncingTab;
    private bool _isMainMuted;
    private bool _isZone2Muted;
    private string _mainZoneName = "MAIN ZONE";
    private string _zone2Name = "ZONE2";
    private string _lastAlbumArtKey = string.Empty;
    private string _activeRadioLogoUrl = string.Empty;
    private string _activeRadioStationName = string.Empty;
    private StreamingItem? _activeRadioStation;
    private int _consecutiveRefreshFailures;
    private int _currentInputIndex = -1;
    private int _pandoraCursorLine;
    private int _tuneInCursorLine;
    private int _favoritesCursorLine;
    private readonly Stack<string?> _tuneInContainerStack = new();
    private readonly Stack<string?> _pandoraContainerStack = new();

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
        InputSourcesItemsControl.ItemsSource = _defaultInputOptions;
        Zone2SourceComboBox.ItemsSource = _defaultInputOptions;
        Zone2SourceComboBox.SelectedIndex = 0;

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

        if (!_pendingTargetVolumeDb.HasValue && _pendingInputCommands.Count == 0)
        {
            _knobCommandTimer.Stop();
            return;
        }

        _knobTickInProgress = true;
        try
        {
            if (_pendingTargetVolumeDb.HasValue)
            {
                double targetDb = _pendingTargetVolumeDb.Value;
                _pendingTargetVolumeDb = null;
                _knobCommandTimer.Stop();
                string formatted = targetDb.ToString("0.0", CultureInfo.InvariantCulture);
                await SendMainCommandNoRefreshAsync($"PutMasterVolumeSet/{formatted}", $"Volume set to {formatted} dB.");
                _currentVolumeDb = targetDb;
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
        if (_pendingTargetVolumeDb.HasValue || _pendingInputCommands.Count != 0)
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

        if (AutoRefreshToggle.IsChecked == true)
        {
            _pollTimer.Start();
        }

        // Automatically scan LAN on startup so available receivers list immediately.
        // If the saved profile IP failed to connect (e.g. DHCP changed IP), auto-connect to the discovered receiver.
        bool autoConnect = _client is null || _consecutiveRefreshFailures > 0;
        await RunLanScanAsync(autoConnectIfFound: autoConnect);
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

    private async void RateAppButton_Click(object sender, RoutedEventArgs e)
    {
        RateAppButton.IsEnabled = false;
        RateNowButton.IsEnabled = false;
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            bool opened = await _reviewPromptService.RequestReviewAsync(hwnd);
            ReviewPromptBanner.Visibility = Visibility.Collapsed;
            if (opened)
            {
                LastStatusText.Text = "Thank you for rating Desktop Remote for Marantz AVR!";
            }
        }
        finally
        {
            RateAppButton.IsEnabled = true;
            RateNowButton.IsEnabled = true;
        }
    }

    private void ReviewLaterButton_Click(object sender, RoutedEventArgs e)
    {
        _reviewPromptService.Snooze();
        ReviewPromptBanner.Visibility = Visibility.Collapsed;
    }

    private void ReviewDismissButton_Click(object sender, RoutedEventArgs e)
    {
        _reviewPromptService.DismissForever();
        ReviewPromptBanner.Visibility = Visibility.Collapsed;
    }

    private void InitializeClients(string receiverIp)
    {
        _client?.Dispose();
        _heosClient?.Dispose();
        _client = new MarantzReceiverClient(receiverIp);
        _heosClient = new HeosClient(receiverIp);
        _tuneInContainerStack.Clear();
        _pandoraContainerStack.Clear();
        _lastAlbumArtKey = string.Empty;
        _activeRadioLogoUrl = string.Empty;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyDarkTitleBar();
    }

    private void ApplyDarkTitleBar()
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            int useDarkMode = 1;
            // DWMWA_USE_IMMERSIVE_DARK_MODE (20 on Win10 20H1+/Win11, 19 on older Win10)
            DwmSetWindowAttribute(hwnd, 20, ref useDarkMode, sizeof(int));
            DwmSetWindowAttribute(hwnd, 19, ref useDarkMode, sizeof(int));

            // DWMWA_CAPTION_COLOR (35): COLORREF is 0x00BBGGRR -> #111214 = 0x00141211
            int captionColor = 0x00141211;
            DwmSetWindowAttribute(hwnd, 35, ref captionColor, sizeof(int));

            // DWMWA_TEXT_COLOR (36): warm gold #E6D6B3 -> 0x00B3D6E6
            int textColor = 0x00B3D6E6;
            DwmSetWindowAttribute(hwnd, 36, ref textColor, sizeof(int));

            // DWMWA_BORDER_COLOR (34): subtle charcoal #3B3E42 -> 0x00423E3B
            int borderColor = 0x00423E3B;
            DwmSetWindowAttribute(hwnd, 34, ref borderColor, sizeof(int));
        }
        catch
        {
            // Older Windows builds that do not support DWM caption tinting gracefully fall back.
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _pollTimer.Stop();
        _knobCommandTimer.Stop();
        _knobRefreshTimer.Stop();
        _client?.Dispose();
        _heosClient?.Dispose();
        base.OnClosed(e);
    }

    private async void ReceiverIpTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await ConnectFromInputAsync();
        }
    }

    private async void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        await ConnectFromInputAsync();
    }

    private async Task ConnectFromInputAsync()
    {
        try
        {
            InitializeClients(ReceiverIpTextBox.Text.Trim());
            _consecutiveRefreshFailures = 0;
            LastStatusText.Text = "Connecting...";
            await RefreshStatusAsync(showSuccessMessage: true, force: true);
            await DiscoverOptionsAsync();
            await SyncActiveStreamingViewAsync();
        }
        catch (Exception ex)
        {
            LastStatusText.Text = $"Connect failed: {FriendlyError(ex)}";
        }
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        await RefreshStatusAsync(showSuccessMessage: true, force: true);
    }

    private async void ScanNetworkButton_Click(object sender, RoutedEventArgs e)
    {
        await RunLanScanAsync(autoConnectIfFound: true);
    }

    private async Task RunLanScanAsync(bool autoConnectIfFound)
    {
        if (_isScanningNetwork)
        {
            return;
        }

        _isScanningNetwork = true;
        try
        {
            ScanNetworkButton.IsEnabled = false;
            ScanNetworkButton.Content = "Scanning...";
            ScanProgressBar.Visibility = Visibility.Visible;
            var progress = new Progress<string>(message => LastStatusText.Text = message);

            IReadOnlyList<DiscoveredReceiver> receivers = await _ssdpDiscoveryService.DiscoverMarantzReceiversAsync(
                TimeSpan.FromSeconds(4), progress);

            DiscoveredReceiverComboBox.ItemsSource = receivers;

            if (receivers.Count == 0)
            {
                if (autoConnectIfFound)
                {
                    LastStatusText.Text = "No Marantz/Denon receivers found. Ensure the receiver is powered on and on the same network.";
                }
                return;
            }

            if (receivers.Count == 1)
            {
                DiscoveredReceiverComboBox.SelectedIndex = 0;
                if (autoConnectIfFound)
                {
                    await ApplyDiscoveredReceiverAsync(receivers[0]);
                }
                else
                {
                    LastStatusText.Text = $"Found {receivers[0].DisplayName}.";
                }
            }
            else
            {
                DiscoveredReceiverComboBox.SelectedIndex = -1;
                if (autoConnectIfFound)
                {
                    DiscoveredReceiverComboBox.IsDropDownOpen = true;
                    LastStatusText.Text = $"Found {receivers.Count} receivers — select one from the dropdown to connect.";
                }
                else
                {
                    LastStatusText.Text = $"Found {receivers.Count} receivers on LAN.";
                }
            }
        }
        catch (Exception ex)
        {
            LastStatusText.Text = $"Network scan failed: {FriendlyError(ex)}";
        }
        finally
        {
            ScanProgressBar.Visibility = Visibility.Collapsed;
            ScanNetworkButton.Content = "Scan LAN";
            ScanNetworkButton.IsEnabled = true;
            _isScanningNetwork = false;
        }
    }

    private async void DiscoveredReceiverComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isScanningNetwork || _isBootstrapping)
        {
            return;
        }

        if (DiscoveredReceiverComboBox.SelectedItem is DiscoveredReceiver receiver)
        {
            await ApplyDiscoveredReceiverAsync(receiver);
        }
    }

    private async Task ApplyDiscoveredReceiverAsync(DiscoveredReceiver receiver)
    {
        ReceiverIpTextBox.Text = receiver.IpAddress;
        LastStatusText.Text = $"Connecting to {receiver.DisplayName}...";

        try
        {
            InitializeClients(receiver.IpAddress);
            _consecutiveRefreshFailures = 0;
            await RefreshStatusAsync(showSuccessMessage: true, force: true);
            await DiscoverOptionsAsync();
            await SyncActiveStreamingViewAsync();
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
        if (AutoRefreshToggle.IsChecked != true)
        {
            return;
        }

        await RefreshStatusAsync(showSuccessMessage: false);
    }

    private async Task RefreshStatusAsync(bool showSuccessMessage = true, bool force = false)
    {
        MarantzReceiverClient? client = _client;
        HeosClient? heos = _heosClient;
        if (client is null)
        {
            if (showSuccessMessage)
            {
                LastStatusText.Text = "Enter receiver IP and click Connect.";
            }
            return;
        }

        if (_isRefreshing && !force)
        {
            return;
        }

        int generation = ++_refreshGeneration;
        _isRefreshing = true;
        try
        {
            MainZoneStatus main = await client.GetZoneStatusAsync(_mainZoneName);

            MainZoneStatus zone2;
            try
            {
                zone2 = await client.GetZoneStatusAsync(_zone2Name);
            }
            catch
            {
                zone2 = new MainZoneStatus
                {
                    ZoneName = _zone2Name,
                    ZonePower = "N/A",
                    InputSource = "--",
                    Volume = "--",
                    MuteState = "--"
                };
            }

            NetAudioStatus net;
            try
            {
                net = await client.GetNetAudioStatusAsync();
            }
            catch
            {
                net = new NetAudioStatus { NowPlaying = string.Empty };
            }

            if (string.IsNullOrWhiteSpace(net.NowPlaying) && heos is not null)
            {
                try
                {
                    if (await heos.CheckAvailabilityAsync())
                    {
                        NetAudioStatus heosStatus = await heos.GetNowPlayingAsync();
                        if (!string.IsNullOrWhiteSpace(heosStatus.NowPlaying))
                        {
                            net = heosStatus;
                        }
                    }
                }
                catch
                {
                    // Ignore HEOS polling errors when receiver does not support HEOS.
                }
            }

            // Ignore stale result if a newer refresh or reconnect superseded this one.
            if (!ReferenceEquals(client, _client) || generation != _refreshGeneration)
            {
                return;
            }

            RenderStatus(main, zone2, net);
            _consecutiveRefreshFailures = 0;

            if (_reviewPromptService.RecordHealthySessionAndShouldPrompt()
                && TrialBanner.Visibility != Visibility.Visible)
            {
                ReviewPromptBanner.Visibility = Visibility.Visible;
            }

            if (showSuccessMessage)
            {
                LastStatusText.Text = "Status updated.";
            }
        }
        catch (ObjectDisposedException)
        {
            // Client was replaced during reconnect — ignore silently.
        }
        catch (Exception ex)
        {
            if (!ReferenceEquals(client, _client) || generation != _refreshGeneration)
            {
                return;
            }

            _consecutiveRefreshFailures++;
            if (_consecutiveRefreshFailures <= 2 || showSuccessMessage)
            {
                LastStatusText.Text = $"Refresh failed: {FriendlyError(ex)}";
            }
        }
        finally
        {
            if (generation == _refreshGeneration)
            {
                _isRefreshing = false;
            }
        }
    }

    private void RenderStatus(MainZoneStatus main, MainZoneStatus zone2, NetAudioStatus net)
    {
        _isMainMuted = string.Equals(main.MuteState, "on", StringComparison.OrdinalIgnoreCase);
        _isZone2Muted = string.Equals(zone2.MuteState, "on", StringComparison.OrdinalIgnoreCase);

        ZoneText.Text = string.IsNullOrWhiteSpace(main.ZoneName) ? "MAIN ZONE" : main.ZoneName;
        PowerText.Text = main.ZonePower;
        InputText.Text = main.InputSource;
        VolumeText.Text = _isMainMuted
            ? "MUTED"
            : (string.IsNullOrWhiteSpace(main.Volume) || main.Volume == "--" ? "-- dB" : $"{main.Volume} dB");

        Zone2StatusText.Text = string.Equals(zone2.ZonePower, "N/A", StringComparison.OrdinalIgnoreCase)
            ? "Not available"
            : $"{zone2.ZonePower} | {zone2.InputSource} | {zone2.Volume} dB" + (_isZone2Muted ? " (Muted)" : string.Empty);

        NowPlayingText.Text = string.IsNullOrWhiteSpace(net.NowPlaying)
            ? "No active stream"
            : net.NowPlaying;

        // Update Now Playing + Album Art card.
        string displayStation = string.Equals(net.Station, "Media Server", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(_activeRadioStationName)
            ? _activeRadioStationName
            : net.Station;

        if (!string.IsNullOrWhiteSpace(net.Track))
        {
            NowPlayingTrackText.Text = net.Track;
            NowPlayingArtistText.Text = net.Artist;
            NowPlayingStationText.Text = string.IsNullOrWhiteSpace(displayStation) ? string.Empty : $"Station: {displayStation}";
        }
        else if (!string.IsNullOrWhiteSpace(displayStation))
        {
            NowPlayingTrackText.Text = displayStation;
            NowPlayingArtistText.Text = string.Empty;
            NowPlayingStationText.Text = string.Empty;
        }
        else
        {
            NowPlayingTrackText.Text = string.IsNullOrWhiteSpace(net.NowPlaying) ? "No active stream" : net.NowPlaying;
            NowPlayingArtistText.Text = string.Empty;
            NowPlayingStationText.Text = string.Empty;
        }

        _ = RefreshAlbumArtAsync(net);

        UpdatePowerButtonAppearance(main.ZonePower);
        UpdateMuteButtonAppearance(_isMainMuted);
        HighlightActiveInputButton(main.InputSource);
        HighlightActiveSoundModeButton(main.SurroundMode);

        if (!_isInputKnobDragging && _pendingInputCommands.Count == 0)
        {
            SyncInputKnobToStatus(main.InputSource);
        }

        if (!_isVolumeKnobDragging && !_pendingTargetVolumeDb.HasValue && !_knobRefreshTimer.IsEnabled)
        {
            SyncVolumeKnobToStatus(main.Volume);
        }

        UpdateKnobVisuals(animate: true);
    }

    private async Task RefreshAlbumArtAsync(NetAudioStatus net)
    {
        MarantzReceiverClient? client = _client;
        if (client is null)
        {
            return;
        }

        string artKey = $"{net.Station}|{net.Track}|{net.Artist}|{net.AlbumArtUrl}|{_activeRadioLogoUrl}";
        if (string.Equals(artKey, _lastAlbumArtKey, StringComparison.Ordinal))
        {
            return;
        }

        string effectiveUrl = net.AlbumArtUrl;
        byte[]? bytes = null;

        // 1. If the receiver itself has album art (e.g. Pandora, or HEOS image_url), try that first
        //    (skip art.asp-jpg on Media Server DLNA streams where SR5010 doesn't serve radio cover art).
        bool isDlnaRadio = string.Equals(net.Station, "Media Server", StringComparison.OrdinalIgnoreCase);
        if (!isDlnaRadio && (net.HasAlbumArt || !string.IsNullOrWhiteSpace(effectiveUrl)))
        {
            bytes = await client.GetAlbumArtBytesAsync(effectiveUrl);
        }

        // 2. If no receiver art was returned (e.g. Internet Radio / Media Server), look up official 600x600
        //    album art for the live song title via iTunes Search, falling back to the station logo.
        if (bytes is null && !string.IsNullOrWhiteSpace(net.Track))
        {
            string itunesUrl = await _radioBrowserService.LookupTrackArtworkUrlAsync(net.Track, net.Artist);
            if (!string.IsNullOrWhiteSpace(itunesUrl))
            {
                bytes = await client.GetAlbumArtBytesAsync(itunesUrl);
            }
        }

        if (bytes is null && isDlnaRadio && !string.IsNullOrWhiteSpace(_activeRadioLogoUrl))
        {
            bytes = await client.GetAlbumArtBytesAsync(_activeRadioLogoUrl);
        }

        if (!ReferenceEquals(client, _client))
        {
            return;
        }

        if (bytes is null || bytes.Length == 0)
        {
            _lastAlbumArtKey = artKey;
            AlbumArtImage.Source = null;
            AlbumArtPlaceholder.Visibility = Visibility.Visible;
            return;
        }

        try
        {
            var bitmap = new BitmapImage();
            using (var ms = new MemoryStream(bytes))
            {
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.DecodePixelWidth = 368;
                bitmap.StreamSource = ms;
                bitmap.EndInit();
            }
            bitmap.Freeze();

            AlbumArtImage.Source = bitmap;
            AlbumArtPlaceholder.Visibility = Visibility.Collapsed;
            _lastAlbumArtKey = artKey;
        }
        catch
        {
            AlbumArtImage.Source = null;
            AlbumArtPlaceholder.Visibility = Visibility.Visible;
        }
    }

    private static void AnimateKnobAngle(RotateTransform? transform, double angle, bool animate)
    {
        if (transform is null)
        {
            return;
        }

        if (!animate)
        {
            // Clear any active animation clock so direct Angle updates apply immediately at 60 FPS.
            transform.BeginAnimation(RotateTransform.AngleProperty, null);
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
        UpdateInputArcRing();
        UpdateVolumeArcRing();
    }

    private void UpdateInputArcRing()
    {
        if (InputTrackArc is null || InputLevelArc is null)
        {
            return;
        }

        const double cx = 82.0;
        const double cy = 82.0;
        const double r = 75.5;
        const double startDeg = -140.0;
        const double endDeg = 140.0;

        if (InputTrackArc.Data is null)
        {
            InputTrackArc.Data = BuildArcGeometry(cx, cy, r, startDeg, endDeg);
        }

        double clampedAngle = Math.Clamp(_inputKnobAngle, startDeg, endDeg);
        if (clampedAngle <= startDeg + 0.5)
        {
            InputLevelArc.Data = null;
            return;
        }

        InputLevelArc.Data = BuildArcGeometry(cx, cy, r, startDeg, clampedAngle);
    }

    private void UpdateVolumeArcRing()
    {
        if (VolumeTrackArc is null || VolumeLevelArc is null)
        {
            return;
        }

        const double cx = 82.0;
        const double cy = 82.0;
        const double r = 75.5;
        const double startDeg = -140.0;
        const double endDeg = 140.0;

        if (VolumeTrackArc.Data is null)
        {
            VolumeTrackArc.Data = BuildArcGeometry(cx, cy, r, startDeg, endDeg);
        }

        double clampedAngle = Math.Clamp(_volumeKnobAngle, startDeg, endDeg);
        if (clampedAngle <= startDeg + 0.5)
        {
            VolumeLevelArc.Data = null;
            return;
        }

        VolumeLevelArc.Data = BuildArcGeometry(cx, cy, r, startDeg, clampedAngle);

        // Warm gold normally, shifting to amber near higher volumes (> -12 dB).
        double activeDb = _pendingTargetVolumeDb ?? _currentVolumeDb;
        VolumeLevelArc.Stroke = activeDb > -12.0
            ? new SolidColorBrush(Color.FromRgb(0xE8, 0x9B, 0x3C))
            : new SolidColorBrush(Color.FromRgb(0xCD, 0xBB, 0x96));
    }

    private static PathGeometry BuildArcGeometry(double cx, double cy, double radius, double startKnobDeg, double endKnobDeg)
    {
        // Convert knob degrees (0 = 12 o'clock) to standard polar radians (0 = 3 o'clock).
        double startRad = (startKnobDeg - 90.0) * Math.PI / 180.0;
        double endRad = (endKnobDeg - 90.0) * Math.PI / 180.0;

        var startPt = new Point(cx + radius * Math.Cos(startRad), cy + radius * Math.Sin(startRad));
        var endPt = new Point(cx + radius * Math.Cos(endRad), cy + radius * Math.Sin(endRad));
        bool isLargeArc = (endKnobDeg - startKnobDeg) > 180.0;

        var figure = new PathFigure { StartPoint = startPt, IsClosed = false };
        figure.Segments.Add(new ArcSegment(endPt, new Size(radius, radius), 0, isLargeArc, SweepDirection.Clockwise, true));

        var geom = new PathGeometry();
        geom.Figures.Add(figure);
        geom.Freeze();
        return geom;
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
        if (InputSourcesItemsControl.ItemsSource is IEnumerable<CommandOption> discovered)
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
        if (!double.TryParse(volume, NumberStyles.Float, CultureInfo.InvariantCulture, out double numericVolume))
        {
            return;
        }

        _currentVolumeDb = numericVolume;
        SyncVolumeKnobToDb(numericVolume);
    }

    private void SyncVolumeKnobToDb(double numericVolume)
    {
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
            await _client.SendZoneCommandAsync(_mainZoneName, command);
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

        // Direct debounced volume set (1.0 dB/step) with speaker-safety limits:
        // - Hard ceiling at 0.0 dB (never jumps to +18 dB)
        // - Max +6.0 dB upward jump per gesture (lowering has no cap)
        // - Single debounced PutMasterVolumeSet command — zero post-release creep!
        double current = _pendingTargetVolumeDb ?? _currentVolumeDb;
        double maxAllowed = Math.Min(MaxSafeVolumeDb, _currentVolumeDb + MaxUpwardJumpDb);
        double next = Math.Round((current + direction) * 2.0, MidpointRounding.AwayFromZero) / 2.0;
        next = Math.Clamp(next, MinVolumeDb, maxAllowed);

        _pendingTargetVolumeDb = next;
        SyncVolumeKnobToDb(next);
        UpdateKnobVisuals(animate: false);
        if (!_isMainMuted)
        {
            VolumeText.Text = $"{next.ToString("0.0", CultureInfo.InvariantCulture)} dB";
        }

        // Debounce: reset timer on every movement so only ONE command is sent 120ms after you stop turning.
        _knobCommandTimer.Stop();
        _knobCommandTimer.Interval = TimeSpan.FromMilliseconds(120);
        _knobCommandTimer.Start();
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

        // Keep only the latest selected source (debounced) so spinning past intermediate inputs doesn't switch through all of them.
        _pendingInputCommands.Clear();
        _pendingInputCommands.Enqueue(selected);
        InputText.Text = selected.Label;
        UpdateKnobVisuals(animate: false);

        _knobCommandTimer.Stop();
        _knobCommandTimer.Interval = TimeSpan.FromMilliseconds(180);
        _knobCommandTimer.Start();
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

        const double stepThreshold = 8.0;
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
            IReadOnlyList<CommandOption> sources = await _client.GetDiscoveredSourcesAsync(_mainZoneName);
            if (sources.Count > 0)
            {
                InputSourcesItemsControl.ItemsSource = sources;
                Zone2SourceComboBox.ItemsSource = sources;
                Zone2SourceComboBox.SelectedIndex = 0;
            }

            SyncInputKnobToStatus(InputText.Text);
            UpdateKnobVisuals(animate: true);
            _ = Dispatcher.InvokeAsync(() => HighlightActiveInputButton(InputText.Text), DispatcherPriority.Loaded);
        }
        catch (Exception ex)
        {
            LastStatusText.Text = $"Source discovery failed: {FriendlyError(ex)}";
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
            await _client.SendZoneCommandAsync(_mainZoneName, command);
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
            await _client.SendZoneCommandAsync(_zone2Name, command);
            LastStatusText.Text = successMessage;
            await RefreshStatusAsync(showSuccessMessage: false);
        }
        catch (Exception ex)
        {
            LastStatusText.Text = $"Zone 2 command failed: {FriendlyError(ex)}";
        }
    }

    private async void PowerToggleButton_Click(object sender, RoutedEventArgs e)
    {
        bool isOn = string.Equals(PowerText.Text, "ON", StringComparison.OrdinalIgnoreCase);
        await ExecuteMainCommandAsync(
            isOn ? "PutZone_OnOff/OFF" : "PutZone_OnOff/ON",
            isOn ? "Power off sent." : "Power on sent.");
    }

    private void UpdatePowerButtonAppearance(string zonePower)
    {
        bool isOn = string.Equals(zonePower, "ON", StringComparison.OrdinalIgnoreCase);

        // Cinema 30 recessed machined metal button with subtle glowing status ring.
        PowerButton.Background = new SolidColorBrush(Color.FromRgb(0x1B, 0x1D, 0x20));
        if (isOn)
        {
            PowerButton.BorderBrush = new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80));
            PowerButton.Foreground = new SolidColorBrush(Color.FromRgb(0xA7, 0xF3, 0xC4));
        }
        else
        {
            PowerButton.BorderBrush = new SolidColorBrush(Color.FromRgb(0xA8, 0x45, 0x45));
            PowerButton.Foreground = new SolidColorBrush(Color.FromRgb(0xDF, 0x8C, 0x8C));
        }
    }

    private void UpdateMuteButtonAppearance(bool isMuted)
    {
        MuteFaceplateButton.Background = new SolidColorBrush(Color.FromRgb(0x1B, 0x1D, 0x20));
        if (isMuted)
        {
            MuteFaceplateButton.BorderBrush = new SolidColorBrush(Color.FromRgb(0xD4, 0xB9, 0x82));
            MuteFaceplateButton.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xE6, 0xA8));
        }
        else
        {
            MuteFaceplateButton.BorderBrush = new SolidColorBrush(Color.FromRgb(0x4E, 0x52, 0x5A));
            MuteFaceplateButton.Foreground = new SolidColorBrush(Color.FromRgb(0xC8, 0xC0, 0xAE));
        }
    }

    private void ApplyActiveButtonStyle(Button button, bool isActive)
    {
        if (isActive)
        {
            button.Background = (Brush)FindResource("ActiveButtonBg");
            button.BorderBrush = new SolidColorBrush(Color.FromRgb(0xD4, 0xB9, 0x82));
            button.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xF6, 0xE0));
        }
        else
        {
            button.ClearValue(Button.BackgroundProperty);
            button.ClearValue(Button.BorderBrushProperty);
            button.ClearValue(Button.ForegroundProperty);
        }
    }

    private void HighlightActiveInputButton(string activeInput)
    {
        string normalized = NormalizeSourceName(activeInput ?? string.Empty);
        if (string.IsNullOrEmpty(normalized))
        {
            return;
        }

        for (int i = 0; i < InputSourcesItemsControl.Items.Count; i++)
        {
            if (InputSourcesItemsControl.ItemContainerGenerator.ContainerFromIndex(i) is not ContentPresenter presenter)
            {
                continue;
            }

            if (VisualTreeHelper.GetChildrenCount(presenter) == 0
                || VisualTreeHelper.GetChild(presenter, 0) is not Button btn)
            {
                continue;
            }

            string code = NormalizeSourceName(btn.Tag as string ?? string.Empty);
            string label = NormalizeSourceName(btn.Content?.ToString() ?? string.Empty);
            bool isMatch = !string.IsNullOrEmpty(code)
                && (normalized == code || normalized == label || normalized.Contains(code) || normalized.Contains(label));
            ApplyActiveButtonStyle(btn, isMatch);
        }
    }

    private void HighlightActiveSoundModeButton(string surroundMode)
    {
        string mode = (surroundMode ?? string.Empty).Trim().ToUpperInvariant();
        foreach (UIElement child in SoundModeGrid.Children)
        {
            if (child is not Button btn)
            {
                continue;
            }

            string tag = (btn.Tag as string ?? string.Empty).ToUpperInvariant();
            bool isMatch = false;
            if (!string.IsNullOrEmpty(mode))
            {
                isMatch = tag switch
                {
                    "PURE DIRECT" => mode.Contains("PURE") || mode == "DIRECT",
                    "MUSIC" => mode.Contains("MUSIC") || mode.Contains("STEREO") || mode.Contains("MCH") || mode.Contains("JAZZ") || mode.Contains("ROCK"),
                    "MOVIE" => mode.Contains("MOVIE") || mode.Contains("DOLBY") || mode.Contains("DTS") || mode.Contains("SURROUND") || mode.Contains("NEURAL") || mode.Contains("ATMOS"),
                    "GAME" => mode.Contains("GAME"),
                    _ => mode == tag
                };
            }

            ApplyActiveButtonStyle(btn, isMatch);
        }
    }

    private async void MuteButton_Click(object sender, RoutedEventArgs e)
    {
        string target = _isMainMuted ? "off" : "on";
        await ExecuteMainCommandAsync($"PutVolumeMute/{target}", _isMainMuted ? "Unmuted." : "Muted.");
    }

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

        await ExecuteMainCommandAsync($"PutZone_InputFunction/{source}", $"Source set to {button.Content ?? source}.");
    }

    private async void ApplyZone2Source_Click(object sender, RoutedEventArgs e)
    {
        if (Zone2SourceComboBox.SelectedItem is not CommandOption source)
        {
            return;
        }

        await ExecuteZone2CommandAsync($"PutZone_InputFunction/{source.Code}", $"Zone 2 source set to {source.Label}.");
    }

    private async void AllZoneStereoOn_Click(object sender, RoutedEventArgs e) =>
        await ExecuteMainCommandAsync("PutZone_AllZoneStereo/ON", "All Zone Stereo ON sent.");

    private async void AllZoneStereoOff_Click(object sender, RoutedEventArgs e) =>
        await ExecuteMainCommandAsync("PutZone_AllZoneStereo/OFF", "All Zone Stereo OFF sent.");

    private async void Zone2OnButton_Click(object sender, RoutedEventArgs e) =>
        await ExecuteZone2CommandAsync("PutZone_OnOff/ON", "Zone 2 on sent.");

    private async void Zone2OffButton_Click(object sender, RoutedEventArgs e) =>
        await ExecuteZone2CommandAsync("PutZone_OnOff/OFF", "Zone 2 off sent.");

    private async void Zone2MuteButton_Click(object sender, RoutedEventArgs e)
    {
        string target = _isZone2Muted ? "off" : "on";
        await ExecuteZone2CommandAsync($"PutVolumeMute/{target}", _isZone2Muted ? "Zone 2 unmuted." : "Zone 2 muted.");
    }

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
        _mainZoneName = string.IsNullOrWhiteSpace(profile.MainZoneName) ? "MAIN ZONE" : profile.MainZoneName;
        _zone2Name = string.IsNullOrWhiteSpace(profile.Zone2Name) ? "ZONE2" : profile.Zone2Name;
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
        string profileName = (ProfileComboBox.SelectedItem as ReceiverProfile)?.Name ?? ProfileComboBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(profileName))
        {
            LastStatusText.Text = "Select or create a profile first.";
            return;
        }

        ReceiverProfile profile = _profiles.FirstOrDefault(p => string.Equals(p.Name, profileName, StringComparison.OrdinalIgnoreCase))
            ?? new ReceiverProfile { Name = profileName };

        profile.IpAddress = ReceiverIpTextBox.Text.Trim();
        profile.MainZoneName = _mainZoneName;
        profile.Zone2Name = _zone2Name;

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
                _mainZoneName = string.IsNullOrWhiteSpace(selected.MainZoneName) ? "MAIN ZONE" : selected.MainZoneName;
                _zone2Name = string.IsNullOrWhiteSpace(selected.Zone2Name) ? "ZONE2" : selected.Zone2Name;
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
        InitializeClients(ReceiverIpTextBox.Text.Trim());
        _consecutiveRefreshFailures = 0;
        await RefreshStatusAsync(showSuccessMessage: false, force: true);
        await DiscoverOptionsAsync();
        await SyncActiveStreamingViewAsync();
    }

    private void UpdateRadioTabBranding(bool isHeos)
    {
        if (isHeos)
        {
            RadioTabBadge.Background = new SolidColorBrush(Color.FromRgb(0x14, 0xD8, 0xCC));
            RadioTabIconText.Text = "T";
            RadioTabIconText.Foreground = new SolidColorBrush(Color.FromRgb(0x0B, 0x1C, 0x1E));
            RadioTabLabel.Text = "TuneIn";
            RadioTabItem.ToolTip = "Native TuneIn Internet Radio (HEOS)";
        }
        else
        {
            RadioTabBadge.Background = new SolidColorBrush(Color.FromRgb(0xD9, 0x8A, 0x2B));
            RadioTabIconText.Text = "♫";
            RadioTabIconText.Foreground = new SolidColorBrush(Color.FromRgb(0x14, 0x16, 0x19));
            RadioTabLabel.Text = "Radio";
            RadioTabItem.ToolTip = "Free Live Internet Radio via Radio Browser (Direct UPnP Stream)";
        }
    }

    private async Task SyncActiveStreamingViewAsync()
    {
        MarantzReceiverClient? client = _client;
        HeosClient? heos = _heosClient;
        if (client is null)
        {
            return;
        }

        // Set Radio vs TuneIn tab branding based on whether the connected AVR supports HEOS.
        bool hasHeos = false;
        if (heos is not null)
        {
            try { hasHeos = await heos.CheckAvailabilityAsync(); } catch { hasHeos = false; }
        }
        if (ReferenceEquals(client, _client))
        {
            UpdateRadioTabBranding(hasHeos);
        }

        // Sync Zone2SourceComboBox with Zone 2's current source if known.
        if (Zone2SourceComboBox.ItemsSource is IEnumerable<CommandOption> z2Sources && !string.IsNullOrWhiteSpace(Zone2StatusText.Text))
        {
            string normalizedZ2 = NormalizeSourceName(Zone2StatusText.Text);
            CommandOption? match = z2Sources.FirstOrDefault(s =>
                normalizedZ2.Contains(NormalizeSourceName(s.Label), StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                Zone2SourceComboBox.SelectedItem = match;
            }
        }

        // Auto-sync the active streaming tab & station list with whatever is currently live on the AVR.
        try
        {
            NetAudioMenu menu = await client.GetNetAudioMenuAsync();
            if (!ReferenceEquals(client, _client) || string.IsNullOrWhiteSpace(menu.NetFunction))
            {
                return;
            }

            bool isNowPlaying = string.Equals(menu.Title, "Now Playing", StringComparison.OrdinalIgnoreCase);

            // If the receiver is actively playing a service and showing its "Now Playing" screen,
            // step back once (CurLeft) to reveal the station list without interrupting playback.
            if (isNowPlaying
                && (string.Equals(menu.NetFunction, "PANDORA", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(menu.NetFunction, "IRADIO", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(menu.NetFunction, "FAVORITES", StringComparison.OrdinalIgnoreCase)))
            {
                await client.SendNetAudioCommandAsync("PutNetAudioCommand/CurLeft");
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    await Task.Delay(900);
                    menu = await client.GetNetAudioMenuAsync();
                    if (!ReferenceEquals(client, _client))
                    {
                        return;
                    }

                    isNowPlaying = string.Equals(menu.Title, "Now Playing", StringComparison.OrdinalIgnoreCase);
                    if (!isNowPlaying && menu.MenuLines.Count > 0)
                    {
                        break;
                    }
                }
            }

            _isSyncingTab = true;
            try
            {
                if (string.Equals(menu.NetFunction, "PANDORA", StringComparison.OrdinalIgnoreCase))
                {
                    StreamingTabControl.SelectedIndex = 0;
                    if (!isNowPlaying && menu.MenuLines.Count > 0)
                    {
                        _pandoraCursorLine = menu.CursorLine;
                        PandoraStationListBox.ItemsSource = menu.MenuLines;
                        PandoraStationListBox.SelectedIndex = menu.CursorLine > 0 && menu.CursorLine <= menu.MenuLines.Count
                            ? menu.CursorLine - 1
                            : 0;
                    }
                }
                else if (string.Equals(menu.NetFunction, "IRADIO", StringComparison.OrdinalIgnoreCase)
                         || string.Equals(menu.NetFunction, "SERVER", StringComparison.OrdinalIgnoreCase))
                {
                    StreamingTabControl.SelectedIndex = 1;
                    if (TuneInStationListBox.ItemsSource is null)
                    {
                        try
                        {
                            StreamingItem? lastRadio = await _radioFavoritesStore.LoadLastPlayedAsync();
                            IReadOnlyList<StreamingItem> topStations = await _radioBrowserService.GetTopStationsAsync();
                            if (ReferenceEquals(client, _client))
                            {
                                List<StreamingItem> combined = topStations.ToList();
                                int focusIndex = 0;

                                if (lastRadio is not null && !string.IsNullOrWhiteSpace(lastRadio.Name))
                                {
                                    _activeRadioStation = lastRadio;
                                    _activeRadioStationName = lastRadio.Name;
                                    _activeRadioLogoUrl = lastRadio.ContainerId;

                                    int existingIdx = combined.FindIndex(s =>
                                        string.Equals(s.MediaId, lastRadio.MediaId, StringComparison.OrdinalIgnoreCase));
                                    if (existingIdx >= 0)
                                    {
                                        focusIndex = existingIdx;
                                    }
                                    else
                                    {
                                        combined.Insert(0, lastRadio);
                                        focusIndex = 0;
                                    }
                                }

                                if (combined.Count > 0)
                                {
                                    TuneInStationListBox.ItemsSource = combined;
                                    TuneInStationListBox.SelectedIndex = focusIndex;
                                    TuneInStationListBox.ScrollIntoView(combined[focusIndex]);
                                }
                            }
                        }
                        catch
                        {
                            // Non-fatal if offline.
                        }
                    }
                }
                else if (string.Equals(menu.NetFunction, "SPOTIFY", StringComparison.OrdinalIgnoreCase))
                {
                    StreamingTabControl.SelectedIndex = 2;
                }
                else if (string.Equals(menu.NetFunction, "FAVORITES", StringComparison.OrdinalIgnoreCase))
                {
                    StreamingTabControl.SelectedIndex = 3;
                    if (!isNowPlaying && menu.MenuLines.Count > 0)
                    {
                        _favoritesCursorLine = menu.CursorLine;
                        FavoritesListBox.ItemsSource = menu.MenuLines;
                        FavoritesListBox.SelectedIndex = menu.CursorLine > 0 && menu.CursorLine <= menu.MenuLines.Count
                            ? menu.CursorLine - 1
                            : 0;
                    }
                }
            }
            finally
            {
                _isSyncingTab = false;
            }
        }
        catch
        {
            // Non-fatal on HEOS models that do not expose legacy formNetAudio_StatusXml.xml.
        }
    }

    private async Task RunStreamingOperationAsync(string busyMessage, Func<Task> action)
    {
        if (_isStreamingBusy)
        {
            return;
        }

        _isStreamingBusy = true;
        StreamingBusyText.Text = busyMessage;
        StreamingBusyOverlay.Visibility = Visibility.Visible;
        StreamingTabControl.IsEnabled = false;
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            await action();
        }
        finally
        {
            Mouse.OverrideCursor = null;
            StreamingBusyOverlay.Visibility = Visibility.Collapsed;
            StreamingTabControl.IsEnabled = true;
            _isStreamingBusy = false;
        }
    }

    private async void StreamingTabControl_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isBootstrapping || _isSyncingTab || _isStreamingBusy || _client is null)
        {
            return;
        }

        // Ignore bubbled SelectionChanged events from child ListBoxes inside the tabs.
        if (!ReferenceEquals(e.OriginalSource, StreamingTabControl))
        {
            return;
        }

        switch (StreamingTabControl.SelectedIndex)
        {
            case 0: // Pandora — only auto-load without interrupting playback (HEOS browse or already on Pandora)
                if (PandoraStationListBox.ItemsSource is null)
                {
                    try
                    {
                        if (_heosClient is not null && await _heosClient.CheckAvailabilityAsync())
                        {
                            OpenPandora_Click(sender, new RoutedEventArgs());
                        }
                        else
                        {
                            NetAudioMenu menu = await _client.GetNetAudioMenuAsync();
                            if (string.Equals(menu.NetFunction, "PANDORA", StringComparison.OrdinalIgnoreCase))
                            {
                                OpenPandora_Click(sender, new RoutedEventArgs());
                            }
                        }
                    }
                    catch
                    {
                        // Ignore silently — user can click Open manually.
                    }
                }
                break;

            case 1: // Radio / TuneIn — Radio Browser & HEOS browse never interrupt playback
                if (TuneInStationListBox.ItemsSource is null)
                {
                    OpenTuneIn_Click(sender, new RoutedEventArgs());
                }
                else
                {
                    FocusActiveRadioStationInList();
                }
                break;

            case 2: // Spotify — status refresh only
                await RefreshStatusAsync(showSuccessMessage: false);
                break;

            case 3: // Favorites — auto-load saved local radio favorites (+ HEOS favorites) without interrupting playback
                try
                {
                    List<StreamingItem> localSaved = await _radioFavoritesStore.LoadAsync();
                    if (_heosClient is not null && await _heosClient.CheckAvailabilityAsync())
                    {
                        IReadOnlyList<StreamingItem> heosFavs = await _heosClient.BrowseAsync(HeosClient.SourceFavorites);
                        localSaved = [.. localSaved, .. heosFavs];
                    }

                    FavoritesListBox.ItemsSource = localSaved;
                    if (localSaved.Count > 0)
                    {
                        FavoritesListBox.SelectedIndex = 0;
                    }
                }
                catch
                {
                    // Non-fatal.
                }
                break;
        }
    }

    private async void OpenPandora_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null)
        {
            LastStatusText.Text = "Connect first.";
            return;
        }

        await RunStreamingOperationAsync("Opening Pandora...", async () =>
        {
            try
        {
            if (_heosClient is not null && await _heosClient.CheckAvailabilityAsync())
            {
                LastStatusText.Text = "Loading Pandora via HEOS...";
                _pandoraContainerStack.Clear();
                IReadOnlyList<StreamingItem> items = await _heosClient.BrowseAsync(HeosClient.SourcePandora);
                PandoraStationListBox.ItemsSource = items;
                if (items.Count > 0)
                {
                    PandoraStationListBox.SelectedIndex = 0;
                }

                LastStatusText.Text = items.Count > 0
                    ? $"Pandora (HEOS) — {items.Count} item(s) loaded."
                    : "Pandora (HEOS) — no items returned. Ensure Pandora is linked in the HEOS app.";
                return;
            }

            // Clear any previous DLNA radio metadata when switching to Pandora.
            _activeRadioStation = null;
            _activeRadioStationName = string.Empty;
            _activeRadioLogoUrl = string.Empty;

            // If already on Pandora with stations visible (not on Now Playing), display immediately.
            NetAudioMenu current = await _client.GetNetAudioMenuAsync();
            if (string.Equals(current.NetFunction, "PANDORA", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(current.Title, "Now Playing", StringComparison.OrdinalIgnoreCase)
                && current.MenuLines.Count > 1)
            {
                _pandoraCursorLine = current.CursorLine;
                PandoraStationListBox.ItemsSource = current.MenuLines;
                PandoraStationListBox.SelectedIndex = current.CursorLine > 0 && current.CursorLine <= current.MenuLines.Count
                    ? current.CursorLine - 1
                    : 0;

                string pageInfo = string.IsNullOrWhiteSpace(current.Footer) ? $"{current.MenuLines.Count} station(s)" : current.Footer;
                LastStatusText.Text = $"Pandora — {current.Title} ({pageInfo})";
                return;
            }

            // Stop any active DLNA/AirPlay stream cleanly before switching to Pandora.
            if (!string.Equals(current.NetFunction, "PANDORA", StringComparison.OrdinalIgnoreCase))
            {
                try { await _client.SendDirectCommandAsync("NS9C"); } catch { }
                await Task.Delay(300);
            }

            LastStatusText.Text = "Opening Pandora...";
            await _client.SelectNetServiceAsync("PANDORA");

            // Poll until the receiver switches to Pandora and populates stations.
            bool navigatedBackFromNowPlaying = false;
            for (int attempt = 0; attempt < 10; attempt++)
            {
                await Task.Delay(1200);
                NetAudioMenu menu = await _client.GetNetAudioMenuAsync();

                bool isPandora = string.Equals(menu.NetFunction, "PANDORA", StringComparison.OrdinalIgnoreCase);
                if (!isPandora)
                {
                    LastStatusText.Text = $"Switching to Pandora... ({attempt + 1}/10)";
                    continue;
                }

                // Ignore the brief "Online Music" top-level transition screen while Pandora is loading.
                if (string.Equals(menu.Title, "Online Music", StringComparison.OrdinalIgnoreCase))
                {
                    LastStatusText.Text = $"Loading Pandora stations... ({attempt + 1}/10)";
                    continue;
                }

                // If on the "Now Playing" screen (no selectable list lines), go back once to reach the station list.
                bool isNowPlaying = menu.MenuLines.Count == 0
                    || string.Equals(menu.Title, "Now Playing", StringComparison.OrdinalIgnoreCase);

                if (isNowPlaying && !navigatedBackFromNowPlaying)
                {
                    navigatedBackFromNowPlaying = true;
                    LastStatusText.Text = "Pandora is playing — opening station list...";
                    await _client.SendNetAudioCommandAsync("PutNetAudioCommand/CurLeft");
                    await Task.Delay(1200);
                    continue;
                }

                if (menu.MenuLines.Count > 1)
                {
                    _pandoraCursorLine = menu.CursorLine;
                    PandoraStationListBox.ItemsSource = menu.MenuLines;
                    PandoraStationListBox.SelectedIndex = menu.CursorLine > 0 && menu.CursorLine <= menu.MenuLines.Count
                        ? menu.CursorLine - 1
                        : 0;

                    string pageInfo = string.IsNullOrWhiteSpace(menu.Footer) ? $"{menu.MenuLines.Count} station(s)" : menu.Footer;
                    LastStatusText.Text = $"Pandora — {menu.Title} ({pageInfo})";
                    await RefreshStatusAsync(showSuccessMessage: false);
                    return;
                }

                LastStatusText.Text = $"Waiting for Pandora stations... ({attempt + 1}/10)";
            }

            await LoadPandoraMenuAsync();
            await RefreshStatusAsync(showSuccessMessage: false);
        }
            catch (Exception ex)
            {
                LastStatusText.Text = $"Open Pandora failed: {FriendlyError(ex)}";
            }
        });
    }

    private async void RefreshPandoraList_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null)
        {
            LastStatusText.Text = "Connect first.";
            return;
        }

        await RunStreamingOperationAsync("Refreshing Pandora...", async () =>
        {
            try
        {
            if (_heosClient is not null && await _heosClient.CheckAvailabilityAsync())
            {
                string? currentCid = _pandoraContainerStack.Count > 0 ? _pandoraContainerStack.Peek() : null;
                IReadOnlyList<StreamingItem> items = await _heosClient.BrowseAsync(HeosClient.SourcePandora, currentCid);
                PandoraStationListBox.ItemsSource = items;
                if (items.Count > 0)
                {
                    PandoraStationListBox.SelectedIndex = 0;
                }

                LastStatusText.Text = $"Pandora (HEOS) — {items.Count} item(s).";
                return;
            }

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
        });
    }

    private async void PandoraBack_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null)
        {
            LastStatusText.Text = "Connect first.";
            return;
        }

        await RunStreamingOperationAsync("Going back...", async () =>
        {
            try
        {
            if (_heosClient is not null && await _heosClient.CheckAvailabilityAsync())
            {
                if (_pandoraContainerStack.Count > 0)
                {
                    _pandoraContainerStack.Pop();
                }

                string? parentCid = _pandoraContainerStack.Count > 0 ? _pandoraContainerStack.Peek() : null;
                IReadOnlyList<StreamingItem> items = await _heosClient.BrowseAsync(HeosClient.SourcePandora, parentCid);
                PandoraStationListBox.ItemsSource = items;
                if (items.Count > 0)
                {
                    PandoraStationListBox.SelectedIndex = 0;
                }

                LastStatusText.Text = $"Pandora (HEOS) — {items.Count} item(s).";
                return;
            }

            await _client.SendNetAudioCommandAsync("PutNetAudioCommand/CurLeft");
            LastStatusText.Text = "Navigating back...";
            await Task.Delay(800);
            await LoadPandoraMenuAsync();
        }
            catch (Exception ex)
            {
                LastStatusText.Text = $"Back failed: {FriendlyError(ex)}";
            }
        });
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

        string label = PandoraStationListBox.SelectedItem?.ToString() ?? "station";
        await RunStreamingOperationAsync($"Playing {label}...", async () =>
        {
            try
        {
            if (PandoraStationListBox.SelectedItem is StreamingItem heosItem && _heosClient is not null)
            {
                if (heosItem.IsContainer && !heosItem.IsPlayable)
                {
                    _pandoraContainerStack.Push(heosItem.ContainerId);
                    IReadOnlyList<StreamingItem> children = await _heosClient.BrowseAsync(HeosClient.SourcePandora, heosItem.ContainerId);
                    PandoraStationListBox.ItemsSource = children;
                    if (children.Count > 0)
                    {
                        PandoraStationListBox.SelectedIndex = 0;
                    }

                    LastStatusText.Text = $"Pandora: {heosItem.Name} ({children.Count} item(s)).";
                    return;
                }

                await _heosClient.PlayItemAsync(heosItem);
                LastStatusText.Text = $"Playing Pandora: {heosItem.Name}";
                await Task.Delay(1200);
                await RefreshStatusAsync(showSuccessMessage: false);
                return;
            }

            string stationName = PandoraStationListBox.SelectedItem?.ToString() ?? "station";
            await SelectLegacyMenuItemAsync(
                PandoraStationListBox,
                _pandoraCursorLine,
                line => _pandoraCursorLine = line,
                "Pandora");
            LastStatusText.Text = $"Playing: {stationName}";
            await RefreshStatusAsync(showSuccessMessage: false);
        }
            catch (Exception ex)
            {
                LastStatusText.Text = $"Play station failed: {FriendlyError(ex)}";
            }
        });
    }

    private async void PandoraThumbUp_Click(object sender, RoutedEventArgs e) =>
        await ExecuteNetCommandAsync("PutNetAudioCommand/ThumbUp", "Pandora: Thumbs Up sent.");

    private async void PandoraThumbDown_Click(object sender, RoutedEventArgs e) =>
        await ExecuteNetCommandAsync("PutNetAudioCommand/ThumbDown", "Pandora: Thumbs Down sent.");

    private async void PandoraPageUp_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null)
        {
            LastStatusText.Text = "Connect first.";
            return;
        }

        await RunStreamingOperationAsync("Loading previous page...", async () =>
        {
            try
            {
                await EnsureNotOnNowPlayingAsync();
                await _client.SendNetAudioCommandAsync("PutNetAudioCommand/CmdPageUp");
                await Task.Delay(700);
                await LoadPandoraMenuAsync();
            }
            catch (Exception ex)
            {
                LastStatusText.Text = $"Page up failed: {FriendlyError(ex)}";
            }
        });
    }

    private async void PandoraPageDown_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null)
        {
            LastStatusText.Text = "Connect first.";
            return;
        }

        await RunStreamingOperationAsync("Loading next page...", async () =>
        {
            try
            {
                await EnsureNotOnNowPlayingAsync();
                await _client.SendNetAudioCommandAsync("PutNetAudioCommand/CmdPageDown");
                await Task.Delay(700);
                await LoadPandoraMenuAsync();
            }
            catch (Exception ex)
            {
                LastStatusText.Text = $"Page down failed: {FriendlyError(ex)}";
            }
        });
    }

    private async Task EnsureNotOnNowPlayingAsync()
    {
        if (_client is null)
        {
            return;
        }

        NetAudioMenu live = await _client.GetNetAudioMenuAsync();
        if (string.Equals(live.Title, "Now Playing", StringComparison.OrdinalIgnoreCase))
        {
            await _client.SendNetAudioCommandAsync("PutNetAudioCommand/CurLeft");
            await Task.Delay(900);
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
            if (_heosClient is not null && await _heosClient.CheckAvailabilityAsync())
            {
                string? currentCid = _pandoraContainerStack.Count > 0 ? _pandoraContainerStack.Peek() : null;
                IReadOnlyList<StreamingItem> items = await _heosClient.BrowseAsync(HeosClient.SourcePandora, currentCid);
                PandoraStationListBox.ItemsSource = items;
                if (items.Count > 0)
                {
                    PandoraStationListBox.SelectedIndex = 0;
                }

                LastStatusText.Text = $"Pandora (HEOS) — {items.Count} item(s).";
                return;
            }

            NetAudioMenu menu = await _client.GetNetAudioMenuAsync();
            if (string.Equals(menu.Title, "Now Playing", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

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

    // ──────────────────────────────────────────────────────────────────
    //  TuneIn (HEOS + Legacy Internet Radio)
    // ──────────────────────────────────────────────────────────────────

    private async void OpenTuneIn_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null)
        {
            LastStatusText.Text = "Connect first.";
            return;
        }

        await RunStreamingOperationAsync("Opening TuneIn...", async () =>
        {
            try
        {
            if (_heosClient is not null && await _heosClient.CheckAvailabilityAsync())
            {
                LastStatusText.Text = "Loading TuneIn via HEOS...";
                _tuneInContainerStack.Clear();
                IReadOnlyList<StreamingItem> items = await _heosClient.BrowseAsync(HeosClient.SourceTuneIn);
                TuneInStationListBox.ItemsSource = items;
                if (items.Count > 0)
                {
                    TuneInStationListBox.SelectedIndex = 0;
                }

                LastStatusText.Text = $"TuneIn (HEOS) — {items.Count} item(s) loaded.";
                return;
            }

            LastStatusText.Text = "Loading live Internet Radio stations...";
            IReadOnlyList<StreamingItem> radioItems = await _radioBrowserService.GetTopStationsAsync();
            TuneInStationListBox.ItemsSource = radioItems;
            if (radioItems.Count > 0)
            {
                TuneInStationListBox.SelectedIndex = 0;
            }

            LastStatusText.Text = $"Internet Radio — {radioItems.Count} live stations loaded. Search or click ▶ to stream.";
        }
            catch (Exception ex)
            {
                LastStatusText.Text = $"Open TuneIn failed: {FriendlyError(ex)}";
            }
        });
    }

    private async void TuneInSearchTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await SearchTuneInAsync();
        }
    }

    private async void SearchTuneIn_Click(object sender, RoutedEventArgs e)
    {
        await SearchTuneInAsync();
    }

    private async Task SearchTuneInAsync()
    {
        if (_client is null)
        {
            LastStatusText.Text = "Connect first.";
            return;
        }

        string query = TuneInSearchTextBox.Text.Trim();
        await RunStreamingOperationAsync(string.IsNullOrWhiteSpace(query) ? "Loading TuneIn..." : $"Searching TuneIn...", async () =>
        {
            try
        {
            if (_heosClient is not null && await _heosClient.CheckAvailabilityAsync())
            {
                LastStatusText.Text = string.IsNullOrWhiteSpace(query)
                    ? "Loading TuneIn..."
                    : $"Searching TuneIn for \"{query}\"...";
                _tuneInContainerStack.Clear();
                IReadOnlyList<StreamingItem> items = await _heosClient.SearchTuneInAsync(query);
                TuneInStationListBox.ItemsSource = items;
                if (items.Count > 0)
                {
                    TuneInStationListBox.SelectedIndex = 0;
                }

                LastStatusText.Text = items.Count > 0
                    ? $"TuneIn — {items.Count} result(s)."
                    : $"TuneIn — no results for \"{query}\".";
                return;
            }

            LastStatusText.Text = string.IsNullOrWhiteSpace(query)
                ? "Loading top Internet Radio stations..."
                : $"Searching live radio for \"{query}\"...";
            IReadOnlyList<StreamingItem> radioItems = await _radioBrowserService.SearchStationsAsync(query);
            TuneInStationListBox.ItemsSource = radioItems;
            if (radioItems.Count > 0)
            {
                TuneInStationListBox.SelectedIndex = 0;
            }

            LastStatusText.Text = radioItems.Count > 0
                ? $"Internet Radio — {radioItems.Count} station(s) found."
                : $"No radio stations found for \"{query}\".";
        }
            catch (Exception ex)
            {
                LastStatusText.Text = $"TuneIn search failed: {FriendlyError(ex)}";
            }
        });
    }

    private async void RefreshTuneInList_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null)
        {
            LastStatusText.Text = "Connect first.";
            return;
        }

        try
        {
            if (_heosClient is not null && await _heosClient.CheckAvailabilityAsync())
            {
                string? currentCid = _tuneInContainerStack.Count > 0 ? _tuneInContainerStack.Peek() : null;
                IReadOnlyList<StreamingItem> items = await _heosClient.BrowseAsync(HeosClient.SourceTuneIn, currentCid);
                TuneInStationListBox.ItemsSource = items;
                if (items.Count > 0)
                {
                    TuneInStationListBox.SelectedIndex = 0;
                }

                LastStatusText.Text = $"TuneIn (HEOS) — {items.Count} item(s).";
                return;
            }

            await LoadLegacyMenuIntoListAsync(TuneInStationListBox, line => _tuneInCursorLine = line, "TuneIn");
        }
        catch (Exception ex)
        {
            LastStatusText.Text = $"TuneIn refresh failed: {FriendlyError(ex)}";
        }
    }

    private async void TuneInBack_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null)
        {
            LastStatusText.Text = "Connect first.";
            return;
        }

        try
        {
            if (_heosClient is not null && await _heosClient.CheckAvailabilityAsync())
            {
                if (_tuneInContainerStack.Count > 0)
                {
                    _tuneInContainerStack.Pop();
                }

                string? parentCid = _tuneInContainerStack.Count > 0 ? _tuneInContainerStack.Peek() : null;
                IReadOnlyList<StreamingItem> items = await _heosClient.BrowseAsync(HeosClient.SourceTuneIn, parentCid);
                TuneInStationListBox.ItemsSource = items;
                if (items.Count > 0)
                {
                    TuneInStationListBox.SelectedIndex = 0;
                }

                LastStatusText.Text = $"TuneIn (HEOS) — {items.Count} item(s).";
                return;
            }

            await _client.SendNetAudioCommandAsync("PutNetAudioCommand/CurLeft");
            await Task.Delay(800);
            await LoadLegacyMenuIntoListAsync(TuneInStationListBox, line => _tuneInCursorLine = line, "TuneIn");
        }
        catch (Exception ex)
        {
            LastStatusText.Text = $"TuneIn back failed: {FriendlyError(ex)}";
        }
    }

    private async void TuneInStationListBox_DoubleClick(object sender, MouseButtonEventArgs e)
        => await PlaySelectedTuneInAsync();

    private async void PlayTuneInStation_Click(object sender, RoutedEventArgs e)
        => await PlaySelectedTuneInAsync();

    private async Task PlaySelectedTuneInAsync()
    {
        if (_client is null)
        {
            LastStatusText.Text = "Connect first.";
            return;
        }

        if (TuneInStationListBox.SelectedIndex < 0)
        {
            LastStatusText.Text = "Select a TuneIn item first.";
            return;
        }

        string itemName = TuneInStationListBox.SelectedItem?.ToString() ?? "station";
        await RunStreamingOperationAsync($"Opening {itemName}...", async () =>
        {
            try
            {
                if (TuneInStationListBox.SelectedItem is StreamingItem radioItem
                    && string.Equals(radioItem.ItemType, "radio_upnp", StringComparison.OrdinalIgnoreCase))
                {
                    _activeRadioStation = radioItem;
                    _activeRadioStationName = radioItem.Name;
                    _activeRadioLogoUrl = radioItem.ContainerId;
                    _ = _radioFavoritesStore.SaveLastPlayedAsync(radioItem);
                    await _radioBrowserService.PlayStreamOnReceiverAsync(
                        ReceiverIpTextBox.Text.Trim(),
                        radioItem.MediaId,
                        radioItem.Name,
                        radioItem.ContainerId);

                    LastStatusText.Text = $"Streaming to AVR: {radioItem.Name}";
                    NowPlayingTrackText.Text = radioItem.Name;
                    NowPlayingArtistText.Text = "Internet Radio (Direct UPnP Stream)";
                    NowPlayingStationText.Text = string.Empty;

                    if (!string.IsNullOrWhiteSpace(radioItem.ContainerId))
                    {
                        _ = RefreshAlbumArtAsync(new NetAudioStatus
                        {
                            Station = "Media Server",
                            Track = radioItem.Name,
                            HasAlbumArt = true,
                            AlbumArtUrl = radioItem.ContainerId
                        });
                    }

                    await Task.Delay(1200);
                    await RefreshStatusAsync(showSuccessMessage: false);
                    return;
                }

                if (TuneInStationListBox.SelectedItem is StreamingItem heosItem && _heosClient is not null)
            {
                if (heosItem.IsContainer && !heosItem.IsPlayable)
                {
                    _tuneInContainerStack.Push(heosItem.ContainerId);
                    IReadOnlyList<StreamingItem> children = await _heosClient.BrowseAsync(HeosClient.SourceTuneIn, heosItem.ContainerId);
                    TuneInStationListBox.ItemsSource = children;
                    if (children.Count > 0)
                    {
                        TuneInStationListBox.SelectedIndex = 0;
                    }

                    LastStatusText.Text = $"TuneIn: {heosItem.Name} ({children.Count} item(s)).";
                    return;
                }

                await _heosClient.PlayItemAsync(heosItem);
                LastStatusText.Text = $"Playing TuneIn: {heosItem.Name}";
                await Task.Delay(1200);
                await RefreshStatusAsync(showSuccessMessage: false);
                return;
            }

            await SelectLegacyMenuItemAsync(
                TuneInStationListBox,
                _tuneInCursorLine,
                line => _tuneInCursorLine = line,
                "TuneIn");
        }
            catch (Exception ex)
            {
                LastStatusText.Text = $"TuneIn play failed: {FriendlyError(ex)}";
            }
        });
    }

    private async void TuneInPageUp_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null)
        {
            LastStatusText.Text = "Connect first.";
            return;
        }

        try
        {
            if (_heosClient is not null && await _heosClient.CheckAvailabilityAsync())
            {
                LastStatusText.Text = "Scroll the TuneIn list directly on HEOS receivers.";
                return;
            }

            await EnsureNotOnNowPlayingAsync();
            await _client.SendNetAudioCommandAsync("PutNetAudioCommand/CmdPageUp");
            await Task.Delay(700);
            await LoadLegacyMenuIntoListAsync(TuneInStationListBox, line => _tuneInCursorLine = line, "TuneIn");
        }
        catch (Exception ex)
        {
            LastStatusText.Text = $"Page up failed: {FriendlyError(ex)}";
        }
    }

    private async void TuneInPageDown_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null)
        {
            LastStatusText.Text = "Connect first.";
            return;
        }

        try
        {
            if (_heosClient is not null && await _heosClient.CheckAvailabilityAsync())
            {
                LastStatusText.Text = "Scroll the TuneIn list directly on HEOS receivers.";
                return;
            }

            await EnsureNotOnNowPlayingAsync();
            await _client.SendNetAudioCommandAsync("PutNetAudioCommand/CmdPageDown");
            await Task.Delay(700);
            await LoadLegacyMenuIntoListAsync(TuneInStationListBox, line => _tuneInCursorLine = line, "TuneIn");
        }
        catch (Exception ex)
        {
            LastStatusText.Text = $"Page down failed: {FriendlyError(ex)}";
        }
    }

    // ──────────────────────────────────────────────────────────────────
    //  Spotify (Spotify Connect + HEOS/NetAudio Transport)
    // ──────────────────────────────────────────────────────────────────

    private async void SwitchToSpotify_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null)
        {
            LastStatusText.Text = "Connect first.";
            return;
        }

        try
        {
            LastStatusText.Text = "Switching receiver to Spotify...";
            try
            {
                await _client.SelectNetServiceAsync("SPOTIFY");
            }
            catch
            {
                await _client.SendZoneCommandAsync(_mainZoneName, "PutZone_InputFunction/NET");
            }

            LastStatusText.Text = "Receiver switched to Spotify / Online Music. Select your Marantz in Spotify Connect to play.";
            await Task.Delay(800);
            await RefreshStatusAsync(showSuccessMessage: false);
        }
        catch (Exception ex)
        {
            LastStatusText.Text = $"Spotify switch failed: {FriendlyError(ex)}";
        }
    }

    private void OpenSpotifyApp_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("spotify:") { UseShellExecute = true });
            LastStatusText.Text = "Opened Spotify app — select your Marantz receiver in Spotify Connect.";
        }
        catch
        {
            try
            {
                Process.Start(new ProcessStartInfo("https://open.spotify.com") { UseShellExecute = true });
                LastStatusText.Text = "Opened Spotify Web Player.";
            }
            catch (Exception ex)
            {
                LastStatusText.Text = $"Could not open Spotify: {ex.Message}";
            }
        }
    }

    private async void TransportPlay_Click(object sender, RoutedEventArgs e)
        => await SendStreamingTransportAsync("play", "NS9A", "Play sent.");

    private async void TransportPause_Click(object sender, RoutedEventArgs e)
        => await SendStreamingTransportAsync("pause", "NS9B", "Pause sent.");

    private async void TransportStop_Click(object sender, RoutedEventArgs e)
        => await SendStreamingTransportAsync("stop", "NS9C", "Stop sent.");

    private async void TransportPrev_Click(object sender, RoutedEventArgs e)
        => await SendStreamingTransportAsync("previous", "NS9E", "Previous track sent.");

    private async void TransportNext_Click(object sender, RoutedEventArgs e)
        => await SendStreamingTransportAsync("next", "NS9D", "Next / Skip sent.");

    private async Task SendStreamingTransportAsync(string heosAction, string directCommand, string successMessage)
    {
        if (_client is null)
        {
            LastStatusText.Text = "Connect first.";
            return;
        }

        try
        {
            if (_heosClient is not null && await _heosClient.CheckAvailabilityAsync())
            {
                switch (heosAction)
                {
                    case "play":
                        await _heosClient.SetPlayStateAsync("play");
                        break;
                    case "pause":
                        await _heosClient.SetPlayStateAsync("pause");
                        break;
                    case "stop":
                        await _heosClient.SetPlayStateAsync("stop");
                        break;
                    case "next":
                        await _heosClient.PlayNextAsync();
                        break;
                    case "previous":
                        await _heosClient.PlayPreviousAsync();
                        break;
                }

                LastStatusText.Text = successMessage;
                await Task.Delay(400);
                await RefreshStatusAsync(showSuccessMessage: false);
                return;
            }

            await _client.SendDirectCommandAsync(directCommand);
            LastStatusText.Text = successMessage;
            await Task.Delay(400);
            await RefreshStatusAsync(showSuccessMessage: false);
        }
        catch (Exception ex)
        {
            LastStatusText.Text = $"Playback command failed: {FriendlyError(ex)}";
        }
    }

    // ──────────────────────────────────────────────────────────────────
    //  Favorites (HEOS Favorites + Legacy Receiver Favorites)
    // ──────────────────────────────────────────────────────────────────

    private async void SaveRadioFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (TuneInStationListBox.SelectedItem is not StreamingItem station
            || !string.Equals(station.ItemType, "radio_upnp", StringComparison.OrdinalIgnoreCase))
        {
            LastStatusText.Text = "Select an Internet Radio station to save to Favorites.";
            return;
        }

        try
        {
            List<StreamingItem> saved = await _radioFavoritesStore.LoadAsync();
            if (saved.Any(s => string.Equals(s.MediaId, station.MediaId, StringComparison.OrdinalIgnoreCase)))
            {
                LastStatusText.Text = $"Already in Favorites: {station.Name}";
                return;
            }

            saved.Add(station);
            await _radioFavoritesStore.SaveAsync(saved);
            LastStatusText.Text = $"Saved to Favorites: {station.Name}";
        }
        catch (Exception ex)
        {
            LastStatusText.Text = $"Save favorite failed: {FriendlyError(ex)}";
        }
    }

    private async void RemoveFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (FavoritesListBox.SelectedItem is not StreamingItem station
            || !string.Equals(station.ItemType, "radio_upnp", StringComparison.OrdinalIgnoreCase))
        {
            LastStatusText.Text = "Select a saved Internet Radio station to remove.";
            return;
        }

        try
        {
            List<StreamingItem> saved = await _radioFavoritesStore.LoadAsync();
            saved.RemoveAll(s => string.Equals(s.MediaId, station.MediaId, StringComparison.OrdinalIgnoreCase));
            await _radioFavoritesStore.SaveAsync(saved);
            FavoritesListBox.ItemsSource = saved;
            if (saved.Count > 0)
            {
                FavoritesListBox.SelectedIndex = 0;
            }

            LastStatusText.Text = $"Removed favorite: {station.Name}";
        }
        catch (Exception ex)
        {
            LastStatusText.Text = $"Remove favorite failed: {FriendlyError(ex)}";
        }
    }

    private async void LoadFavorites_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null)
        {
            LastStatusText.Text = "Connect first.";
            return;
        }

        await RunStreamingOperationAsync("Loading Favorites...", async () =>
        {
            try
            {
                List<StreamingItem> localSaved = await _radioFavoritesStore.LoadAsync();

                if (_heosClient is not null && await _heosClient.CheckAvailabilityAsync())
                {
                    LastStatusText.Text = "Loading Favorites...";
                    IReadOnlyList<StreamingItem> heosFavs = await _heosClient.BrowseAsync(HeosClient.SourceFavorites);
                    List<StreamingItem> combined = [.. localSaved, .. heosFavs];
                    FavoritesListBox.ItemsSource = combined;
                    if (combined.Count > 0)
                    {
                        FavoritesListBox.SelectedIndex = 0;
                    }

                    LastStatusText.Text = combined.Count > 0
                        ? $"Favorites — {combined.Count} item(s) loaded."
                        : "No Favorites saved yet.";
                    return;
                }

                if (localSaved.Count > 0)
                {
                    FavoritesListBox.ItemsSource = localSaved;
                    FavoritesListBox.SelectedIndex = 0;
                    LastStatusText.Text = $"Saved Radio Favorites — {localSaved.Count} station(s).";
                    return;
                }

                LastStatusText.Text = "Loading receiver Favorites...";
                await _client.SelectNetServiceAsync("FAVORITES");
                await Task.Delay(1500);
                await LoadLegacyMenuIntoListAsync(FavoritesListBox, line => _favoritesCursorLine = line, "Favorites");
            }
            catch (Exception ex)
            {
                LastStatusText.Text = $"Load Favorites failed: {FriendlyError(ex)}";
            }
        });
    }

    private async void FavoritesListBox_DoubleClick(object sender, MouseButtonEventArgs e)
        => await PlaySelectedFavoriteAsync();

    private async void PlayFavorite_Click(object sender, RoutedEventArgs e)
        => await PlaySelectedFavoriteAsync();

    private async Task PlaySelectedFavoriteAsync()
    {
        if (_client is null)
        {
            LastStatusText.Text = "Connect first.";
            return;
        }

        if (FavoritesListBox.SelectedIndex < 0)
        {
            LastStatusText.Text = "Select a favorite first.";
            return;
        }

        string favName = FavoritesListBox.SelectedItem?.ToString() ?? "favorite";
        await RunStreamingOperationAsync($"Playing {favName}...", async () =>
        {
            try
            {
                if (FavoritesListBox.SelectedItem is StreamingItem radioFav
                    && string.Equals(radioFav.ItemType, "radio_upnp", StringComparison.OrdinalIgnoreCase))
                {
                    _activeRadioStation = radioFav;
                    _activeRadioStationName = radioFav.Name;
                    _activeRadioLogoUrl = radioFav.ContainerId;
                    _ = _radioFavoritesStore.SaveLastPlayedAsync(radioFav);
                    FocusActiveRadioStationInList();
                    await _radioBrowserService.PlayStreamOnReceiverAsync(
                        ReceiverIpTextBox.Text.Trim(),
                        radioFav.MediaId,
                        radioFav.Name,
                        radioFav.ContainerId);

                    LastStatusText.Text = $"Streaming Favorite: {radioFav.Name}";
                    NowPlayingTrackText.Text = radioFav.Name;
                    NowPlayingArtistText.Text = "Internet Radio (Saved Favorite)";
                    NowPlayingStationText.Text = string.Empty;

                    if (!string.IsNullOrWhiteSpace(radioFav.ContainerId))
                    {
                        _ = RefreshAlbumArtAsync(new NetAudioStatus
                        {
                            Station = "Media Server",
                            Track = radioFav.Name,
                            HasAlbumArt = true,
                            AlbumArtUrl = radioFav.ContainerId
                        });
                    }

                    await Task.Delay(1200);
                    await RefreshStatusAsync(showSuccessMessage: false);
                    return;
                }

                if (FavoritesListBox.SelectedItem is StreamingItem heosItem && _heosClient is not null)
            {
                await _heosClient.PlayItemAsync(heosItem);
                LastStatusText.Text = $"Playing Favorite: {heosItem.Name}";
                await Task.Delay(1200);
                await RefreshStatusAsync(showSuccessMessage: false);
                return;
            }

            await SelectLegacyMenuItemAsync(
                FavoritesListBox,
                _favoritesCursorLine,
                line => _favoritesCursorLine = line,
                "Favorites");
        }
            catch (Exception ex)
            {
                LastStatusText.Text = $"Play favorite failed: {FriendlyError(ex)}";
            }
        });
    }

    // ──────────────────────────────────────────────────────────────────
    //  Shared Legacy NetAudio Menu Helpers
    // ──────────────────────────────────────────────────────────────────

    private void FocusActiveRadioStationInList()
    {
        if (_activeRadioStation is null || TuneInStationListBox.ItemsSource is not IEnumerable<StreamingItem> current)
        {
            return;
        }

        List<StreamingItem> items = current.ToList();
        int idx = items.FindIndex(s =>
            string.Equals(s.MediaId, _activeRadioStation.MediaId, StringComparison.OrdinalIgnoreCase));

        if (idx < 0)
        {
            items.Insert(0, _activeRadioStation);
            TuneInStationListBox.ItemsSource = items;
            idx = 0;
        }

        TuneInStationListBox.SelectedIndex = idx;
        TuneInStationListBox.ScrollIntoView(items[idx]);
    }

    private async Task LoadLegacyMenuIntoListAsync(ListBox targetList, Action<int> setCursorLine, string label)
    {
        if (_client is null)
        {
            return;
        }

        NetAudioMenu menu = await _client.GetNetAudioMenuAsync();

        // Don't clobber the browsable station list with the receiver's "Now Playing" screen or single-item "Attributes" popup.
        if (string.Equals(menu.Title, "Now Playing", StringComparison.OrdinalIgnoreCase)
            || (menu.MenuLines.Count == 1 && string.Equals(menu.MenuLines[0], "Attributes", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        setCursorLine(menu.CursorLine);
        targetList.ItemsSource = menu.MenuLines;

        if (menu.MenuLines.Count > 0 && menu.CursorLine > 0 && menu.CursorLine <= menu.MenuLines.Count)
        {
            targetList.SelectedIndex = menu.CursorLine - 1;
        }
        else if (menu.MenuLines.Count > 0)
        {
            targetList.SelectedIndex = 0;
        }

        string pageInfo = string.IsNullOrWhiteSpace(menu.Footer) ? $"{menu.MenuLines.Count} item(s)" : menu.Footer;
        LastStatusText.Text = $"{label} — {menu.Title} ({pageInfo})";
    }

    private async Task SelectLegacyMenuItemAsync(
        ListBox targetList,
        int currentCursorLine,
        Action<int> setCursorLine,
        string label)
    {
        if (_client is null || targetList.SelectedIndex < 0)
        {
            return;
        }

        string selectedName = targetList.SelectedItem?.ToString() ?? label;

        // Re-read the live receiver menu; if it is currently on "Now Playing", step back to the list first.
        NetAudioMenu liveMenu = await _client.GetNetAudioMenuAsync();
        if (string.Equals(liveMenu.Title, "Now Playing", StringComparison.OrdinalIgnoreCase))
        {
            await _client.SendNetAudioCommandAsync("PutNetAudioCommand/CurLeft");
            await Task.Delay(900);
            liveMenu = await _client.GetNetAudioMenuAsync();
        }

        int liveCursor = liveMenu.CursorLine > 0 ? liveMenu.CursorLine : (currentCursorLine > 0 ? currentCursorLine : 1);

        // Locate the clicked station on the live page by name (falls back to SelectedIndex + 1).
        int liveMatchIdx = -1;
        for (int i = 0; i < liveMenu.MenuLines.Count; i++)
        {
            if (string.Equals(liveMenu.MenuLines[i], selectedName, StringComparison.OrdinalIgnoreCase))
            {
                liveMatchIdx = i;
                break;
            }
        }

        int targetLine = liveMatchIdx >= 0 ? liveMatchIdx + 1 : targetList.SelectedIndex + 1;
        int delta = targetLine - liveCursor;

        // Mirror Marantz's own NetAudio/index.js: batch CurUp/CurDown + osThreadSleep/50 + CurEnter in one POST.
        var commands = new List<string>();
        if (delta != 0)
        {
            string direction = delta > 0 ? "PutNetAudioCommand/CurDown" : "PutNetAudioCommand/CurUp";
            for (int i = 0; i < Math.Abs(delta); i++)
            {
                commands.Add(direction);
                commands.Add("osThreadSleep/50");
            }
        }

        commands.Add("PutNetAudioCommand/CurEnter");
        await _client.SendNetAudioCommandsAsync(commands);

        setCursorLine(targetLine);
        LastStatusText.Text = $"{label}: {selectedName}";
        await Task.Delay(1200);
        await LoadLegacyMenuIntoListAsync(targetList, setCursorLine, label);
        await RefreshStatusAsync(showSuccessMessage: false);
    }
}