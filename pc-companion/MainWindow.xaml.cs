using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Application = System.Windows.Application;

namespace PcCompanion;

public partial class MainWindow : Window, System.ComponentModel.INotifyPropertyChanged
{
    private App App => (App)Application.Current;

    public ObservableCollection<ClipboardHistoryItem> HistoryItems => App.HistoryStore.Items;
    public ObservableCollection<PairedDevice> PairedDevices { get; } = new();
    public ObservableCollection<PcTransfer> SentTransfers => App.TransferManager.SentTransfers;
    public ObservableCollection<PcTransfer> ReceivedTransfers => App.TransferManager.ReceivedTransfers;
    public BulkObservableCollection<TvFile> TvFiles { get; } = new();
    public ObservableCollection<SavedTv> SavedTvs { get; } = new();
    public ObservableCollection<AdbDevice> PhoneScreenDevices { get; } = new();
    public ObservableCollection<TvBreadcrumb> TvBreadcrumbs { get; } = new();
    public ObservableCollection<InstalledApp> RemoteApps { get; } = new();

    private bool _isTvSelecting;
    // Drives per-card checkbox visibility - hidden until Ctrl/Shift-click
    // starts a selection (mirrors the phone app's long-press-to-select),
    // rather than always showing a checkbox on every card.
    public bool IsTvSelecting
    {
        get => _isTvSelecting;
        set
        {
            if (_isTvSelecting == value) return;
            _isTvSelecting = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsTvSelecting)));
        }
    }

    private string? _screenViewError;
    public string? ScreenViewError
    {
        get => _screenViewError;
        set
        {
            _screenViewError = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(ScreenViewError)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(HasScreenViewError)));
        }
    }
    public bool HasScreenViewError => !string.IsNullOrEmpty(ScreenViewError);

    public bool IsTvConnectedForInstall => App.TvAdbClient.IsConnected;

    /// <summary>
    /// This PC's own real LAN IP. A plain "first up, non-loopback IPv4
    /// adapter" scan (the original approach here) picks up whatever
    /// NetworkInterface.GetAllNetworkInterfaces() happens to list first -
    /// on a dev machine that's very often a WSL/Hyper-V/VPN virtual
    /// adapter (e.g. 172.x from a Hyper-V default switch), not the real
    /// Wi-Fi/Ethernet adapter other devices on the LAN can actually reach.
    /// Requiring a real default gateway filters those out: a virtual
    /// switch adapter has no gateway of its own, while an actual LAN
    /// connection always does.
    /// </summary>
    public string MyIpAddress
    {
        get
        {
            foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is System.Net.NetworkInformation.NetworkInterfaceType.Loopback or System.Net.NetworkInformation.NetworkInterfaceType.Tunnel) continue;

                var ipProps = nic.GetIPProperties();
                var hasGateway = ipProps.GatewayAddresses.Any(g => g.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                    && !g.Address.Equals(System.Net.IPAddress.Any));
                if (!hasGateway) continue;

                foreach (var addr in ipProps.UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                    return addr.Address.ToString();
                }
            }
            return "Not connected to a network";
        }
    }

    private string? _remoteActionError;
    public string? RemoteActionError
    {
        get => _remoteActionError;
        set { _remoteActionError = value; OnPropertyChanged(nameof(RemoteActionError)); OnPropertyChanged(nameof(HasRemoteActionError)); }
    }
    public bool HasRemoteActionError => !string.IsNullOrEmpty(RemoteActionError);

    // Keyboard control for the Remote tab. Created once and kept for the
    // window's lifetime; it holds the arrow-key mode and the repeat throttle
    // state, both of which must survive across individual key presses.
    private RemoteKeyboardController? _remoteKeyboard;
    private RemoteKeyboardController RemoteKeyboard
    {
        get
        {
            if (_remoteKeyboard is null)
            {
                _remoteKeyboard = new RemoteKeyboardController(SendRemoteKeyEventAsync);
                _remoteKeyboard.ArrowModeChanged += () =>
                {
                    OnPropertyChanged(nameof(IsArrowModeNavigate));
                    OnPropertyChanged(nameof(IsArrowModeMedia));
                };
            }
            return _remoteKeyboard;
        }
    }

    public bool IsArrowModeNavigate => RemoteKeyboard.ArrowMode == RemoteArrowMode.Navigate;
    public bool IsArrowModeMedia => RemoteKeyboard.ArrowMode == RemoteArrowMode.Media;

    /// <summary>
    /// Polls the TV's playback state while the Remote tab is open so the
    /// arrow-key mode follows what's actually on screen. Plain ADB has no
    /// push notification for playback starting or stopping, so a slow timer
    /// is the only way to track it; it runs only while the tab is visible,
    /// and stops as soon as the user navigates away.
    /// </summary>
    private System.Windows.Threading.DispatcherTimer? _playbackModeTimer;

    /// <summary>
    /// Set once the user presses V or clicks the toggle, and cleared when
    /// they leave the Remote tab. While set, auto-detection stops changing
    /// the mode - an explicit choice outranks a guess for the rest of the
    /// visit, otherwise the next poll would silently undo it.
    /// </summary>
    private bool _arrowModeManuallySet;

    // Cursor mode needs TV Bridge Cursor installed on the TV (via the phone
    // app's Install screen - PC Companion doesn't carry its own copy to
    // sideload) plus its accessibility service enabled. Three states rather
    // than a bool: "haven't checked yet" is distinct from "checked, not
    // installed" so the touchpad area doesn't flash a false negative before
    // the check completes.
    private bool? _isCursorCompanionInstalled;
    public bool? IsCursorCompanionInstalled
    {
        get => _isCursorCompanionInstalled;
        set
        {
            _isCursorCompanionInstalled = value;
            OnPropertyChanged(nameof(IsCursorCompanionInstalled));
            OnPropertyChanged(nameof(IsCursorReady));
            OnPropertyChanged(nameof(IsCursorNotReady));
        }
    }
    public bool IsCursorReady => IsCursorCompanionInstalled == true;
    public bool IsCursorNotReady => IsCursorCompanionInstalled == false;

    // Install APK page state machine: DropZone (nothing queued) -> Confirming
    // (reviewing/removing before committing) -> Installing (running through
    // the queue one at a time, matching adb install's own one-device-at-a-
    // time serial behavior; more APKs can be queued while it runs) -> Done (drop zone again, with the last run's
    // summary above it until the next APK is queued).
    public enum ApkPageStage { DropZone, Confirming, Installing, Done }

    private ApkPageStage _apkStage = ApkPageStage.DropZone;
    public ApkPageStage ApkStage
    {
        get => _apkStage;
        set
        {
            _apkStage = value;
            OnPropertyChanged(nameof(ApkStage));
            OnPropertyChanged(nameof(IsApkDropZone));
            OnPropertyChanged(nameof(IsApkConfirming));
            OnPropertyChanged(nameof(IsApkInstalling));
            OnPropertyChanged(nameof(IsApkDone));
            OnPropertyChanged(nameof(IsApkTargetUnlocked));
        }
    }
    public bool IsApkDropZone => ApkStage == ApkPageStage.DropZone;
    public bool IsApkConfirming => ApkStage == ApkPageStage.Confirming;
    public bool IsApkInstalling => ApkStage == ApkPageStage.Installing;
    public bool IsApkDone => ApkStage == ApkPageStage.Done;
    // One run goes to one device.
    public bool IsApkTargetUnlocked => !IsApkInstalling;

    public BulkObservableCollection<ApkQueueItem> ApkQueue { get; } = new();
    // A phone only receives the file, so it says "send"; a TV really is installed to.
    public string ApkInstallButtonLabel
    {
        get
        {
            var verb = IsApkTargetPhone ? "Send" : "Install";
            return ApkQueue.Count == 1 ? verb : $"{verb} all {ApkQueue.Count}";
        }
    }

    public enum ApkInstallTarget { Tv, Phone }

    private ApkInstallTarget _apkTarget = ApkInstallTarget.Tv;
    public ApkInstallTarget ApkTarget
    {
        get => _apkTarget;
        set
        {
            // A finished run's summary belongs to the old target.
            if (value != _apkTarget && IsApkDone) ResetApkQueue();
            _apkTarget = value;
            OnPropertyChanged(nameof(ApkTarget));
            OnPropertyChanged(nameof(IsApkTargetTv));
            OnPropertyChanged(nameof(IsApkTargetPhone));
            OnPropertyChanged(nameof(ApkInstallTargetLabel));
            OnPropertyChanged(nameof(ApkInstallButtonLabel));
            if (value == ApkInstallTarget.Phone) RefreshSelectedInstallApkPhone();
        }
    }
    public bool IsApkTargetTv => ApkTarget == ApkInstallTarget.Tv;
    public bool IsApkTargetPhone => ApkTarget == ApkInstallTarget.Phone;

    // Install APK's phone target pushes over the same clipboard-bridge
    // protocol as Copy-to-PC/PC-to-phone (self-healing IP, no ADB wireless
    // debugging session to keep alive) - PairedDevices (already populated
    // from SettingsStore by RefreshPairedDevices) is reused directly rather
    // than keeping a second phone list in sync.
    private PairedDevice? _selectedInstallApkPhone;
    public PairedDevice? SelectedInstallApkPhone
    {
        get => _selectedInstallApkPhone;
        set { _selectedInstallApkPhone = value; OnPropertyChanged(nameof(SelectedInstallApkPhone)); OnPropertyChanged(nameof(ApkInstallTargetLabel)); }
    }

    private void RefreshSelectedInstallApkPhone()
    {
        if (SelectedInstallApkPhone != null && PairedDevices.Contains(SelectedInstallApkPhone)) return;
        SelectedInstallApkPhone = PairedDevices.FirstOrDefault(d => d.IsPrimary) ?? PairedDevices.FirstOrDefault();
    }

    // Saved name of the connected TV, its IP if it has none.
    private string? ConnectedTvName =>
        App.SettingsStore.Settings.SavedTvs.FirstOrDefault(t => t.Host == App.TvAdbClient.ConnectedHost) is { Name.Length: > 0 } tv
            ? tv.Name
            : App.TvAdbClient.ConnectedHost;

    public string ApkInstallTargetLabel => ApkTarget == ApkInstallTarget.Tv
        ? $"📺 Installing to {ConnectedTvName}"
        : SelectedInstallApkPhone != null ? $"📱 Sending to {SelectedInstallApkPhone.DeviceName}" : "📱 No paired phone found";

    private int _apkInstalledCount;
    public int ApkInstalledCount
    {
        get => _apkInstalledCount;
        set { _apkInstalledCount = value; OnPropertyChanged(nameof(ApkInstalledCount)); }
    }

    private int _apkFailedCount;
    public int ApkFailedCount
    {
        get => _apkFailedCount;
        set { _apkFailedCount = value; OnPropertyChanged(nameof(ApkFailedCount)); }
    }
    private string _apkResultTitle = "";
    public string ApkResultTitle
    {
        get => _apkResultTitle;
        set { _apkResultTitle = value; OnPropertyChanged(nameof(ApkResultTitle)); }
    }

    private bool _showApkPhoneNote;
    public bool ShowApkPhoneNote
    {
        get => _showApkPhoneNote;
        set { _showApkPhoneNote = value; OnPropertyChanged(nameof(ShowApkPhoneNote)); }
    }

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(name));

    private const string TvRootPath = "/sdcard";
    private string _tvCurrentPath = TvRootPath;
    private bool _tvGridView = true;

    // Sort control for the TV Files grid/list - session-only (not persisted
    // to SettingsStore), same as _tvGridView above. Re-clicking the same
    // sort mode flips ascending/descending instead of doing nothing.
    private enum TvSortMode { Name, DateModified, Size }
    private TvSortMode _tvSortMode = TvSortMode.Name;
    private bool _tvSortDescending;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int pvAttribute, int cbAttribute);

    private const int DwmwaCaptionColor = 35;
    private const int DwmwaTextColor = 36;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = this;

        SourceInitialized += (_, _) => ApplyTitleBarTheme();
        RefreshPairedDevices();
        RefreshSavedTvs();
        App.TvAdbClient.ConnectionLost += () => Dispatcher.BeginInvoke(OnTvConnectionLost);

        DeviceNameBox.Text = App.SettingsStore.Settings.DeviceName;
        PortBox.Text = App.SettingsStore.Settings.Port.ToString();
        MaxHistoryBox.Text = App.SettingsStore.Settings.MaxHistoryItems.ToString();
        LaunchAtStartupCheck.IsChecked = App.SettingsStore.Settings.LaunchAtStartup;
        AutoSendImagesCheck.IsChecked = App.SettingsStore.Settings.AutoSendImagesToPhone;
        SendImagesAsFileCheck.IsChecked = App.SettingsStore.Settings.SendImagesAsFileToPhone;
        AutoSendTextCheck.IsChecked = App.SettingsStore.Settings.AutoSendTextToPhone;
        AutoSendFilesCheck.IsChecked = App.SettingsStore.Settings.AutoSendFilesToPhone;
        AutoSendFoldersCheck.IsChecked = App.SettingsStore.Settings.AutoSendFoldersToPhone;

        AutoDetectArrowModeCheck.IsChecked = App.SettingsStore.Settings.AutoDetectArrowMode;

        ReceiveFilesCheck.IsChecked = App.SettingsStore.Settings.ReceiveFilesFromPhone;
        ReceivedFilesFolderBox.Text = App.SettingsStore.Settings.ReceivedFilesFolder ?? "";
        UpdateReceiveFilesFolderVisibility();

        Activated += (_, _) => { RefreshPairedDevices(); RefreshSavedTvs(); };

        var lastTv = App.SettingsStore.Settings.SavedTvs.LastOrDefault();
        if (lastTv != null)
        {
            TvHostBox.Text = lastTv.Host;
            TvPortBox.Text = lastTv.Port.ToString();
            _ = AutoConnectTvAsync(lastTv);
        }
    }

    /// <summary>
    /// Silently retries the last-used TV once at startup so the tab is ready
    /// to browse without re-entering the IP every time - a failure (TV off,
    /// moved networks) just leaves the connect form showing with the host
    /// pre-filled, not an error dialog, since this runs unprompted.
    /// </summary>
    private async Task AutoConnectTvAsync(SavedTv tv)
    {
        TvStatusText.Text = "Reconnecting to last TV…";
        // Quick search only, so a TV that is switched off doesn't hold startup up.
        var host = await LocateTvAsync(tv, PhoneFinder.QuickBlocks) ?? tv.Host;
        var result = await App.TvAdbClient.ConnectAsync(host, tv.Port);
        if (result.IsSuccess)
        {
            if (FindSavedTv(tv.Host, tv.Port) is { } moved) MoveTv(moved, host, tv.Port);
            await SaveTvMacAsync(host, tv.Port);
        }
        else
        {
            TvStatusText.Text = "";
            return;
        }
        TvStatusText.Text = "Connected.";
        TvConnectPanel.Visibility = Visibility.Collapsed;
        TvBrowserPanel.Visibility = Visibility.Visible;
        _tvCurrentPath = TvRootPath;
        ApplyTvViewMode();
        RefreshSavedTvs();
        await RefreshTvFilesAsync();
    }

    /// <summary>Same screen reset as pressing Disconnect, so no page keeps showing a TV that is gone.</summary>
    private void OnTvConnectionLost()
    {
        // A connect made since the event was raised wins.
        if (App.TvAdbClient.IsConnected) return;

        TvFiles.Clear();
        TvConnectPanel.Visibility = Visibility.Visible;
        TvBrowserPanel.Visibility = Visibility.Collapsed;
        TvStatusText.Text = "Lost connection to the TV.";
        RefreshSavedTvs();
    }

    private void ApplyTitleBarTheme()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        // DWMWA_CAPTION_COLOR/DWMWA_TEXT_COLOR expect COLORREF (0x00BBGGRR),
        // not the ARGB order WPF brushes use - only supported on Windows 11
        // (build 22000+); the call is a no-op on older Windows, which is fine,
        // it just keeps the default title bar there.
        var captionColor = ToColorRef(0x0B, 0x16, 0x15);
        var textColor = ToColorRef(0xEE, 0xF7, 0xF4);
        DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref captionColor, sizeof(int));
        DwmSetWindowAttribute(hwnd, DwmwaTextColor, ref textColor, sizeof(int));
    }

    private static int ToColorRef(byte r, byte g, byte b) => r | (g << 8) | (b << 16);

    private void UpdateReceiveFilesFolderVisibility()
    {
        ReceiveFilesFolderPanel.Visibility = ReceiveFilesCheck.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnReceiveFilesCheckChanged(object sender, RoutedEventArgs e) => UpdateReceiveFilesFolderVisibility();

    private void OnBrowseReceivedFilesFolderClick(object sender, RoutedEventArgs e)
    {
        var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Choose where files received from your phone are saved",
            UseDescriptionForTitle = true,
        };
        if (!string.IsNullOrWhiteSpace(ReceivedFilesFolderBox.Text) && Directory.Exists(ReceivedFilesFolderBox.Text))
        {
            dialog.SelectedPath = ReceivedFilesFolderBox.Text;
        }
        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            ReceivedFilesFolderBox.Text = dialog.SelectedPath;
        }
    }

    /// <summary>
    /// PairedDevices is a snapshot copy, not a live view over
    /// SettingsStore.Settings.PairedDevices - a background push (which can
    /// pair a new device or update an existing one's name) updates the
    /// latter directly, so without this the window kept showing whatever it
    /// looked like when first opened, including a device's name never
    /// refreshing after the first (buggy) pairing attempt. Re-synced on
    /// every window activation rather than needing a full event/notify
    /// pipeline from the server thread, since "reopen the window and glance
    /// at it" is the realistic usage pattern here.
    /// </summary>
    private void RefreshPairedDevices()
    {
        PairedDevices.Clear();
        foreach (var device in App.SettingsStore.Settings.PairedDevices) PairedDevices.Add(device);
        RefreshSelectedInstallApkPhone();
        RefreshSelectedSendPhone();
    }

    private void RefreshSavedTvs()
    {
        SavedTvs.Clear();
        foreach (var tv in App.SettingsStore.Settings.SavedTvs)
        {
            tv.IsConnected = App.TvAdbClient.IsConnected && App.TvAdbClient.ConnectedHost == tv.Host && App.TvAdbClient.ConnectedPort == tv.Port;
            SavedTvs.Add(tv);
        }
        OnPropertyChanged(nameof(IsTvConnectedForInstall));
        OnPropertyChanged(nameof(SendTargetProblem));
    }

    private void OnTvSectionDisconnectClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not SavedTv tv) return;
        if (App.TvAdbClient.ConnectedHost != tv.Host || App.TvAdbClient.ConnectedPort != tv.Port) return;

        App.TvAdbClient.Disconnect();
        TvFiles.Clear();
        TvConnectPanel.Visibility = Visibility.Visible;
        TvBrowserPanel.Visibility = Visibility.Collapsed;
        TvStatusText.Text = "";
        RefreshSavedTvs();
    }

    private void OnTvSectionPowerClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not SavedTv tv) return;
        new TvPowerWindow(App.SonyControl, tv.Host).ShowDialog();
    }

    /// <summary>
    /// Handles a TV whose IP changed since it was saved - the dialog itself
    /// connects (so a bad IP shows its error without leaving this handler),
    /// then the stored entry's Host is updated in place and this becomes the
    /// active TV, same as a normal successful connect.
    /// </summary>
    private async void OnTvSectionReconnectClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not SavedTv tv) return;
        if (sender is not System.Windows.Controls.Button button) return;

        button.IsEnabled = false;
        button.Content = "Searching…";
        var host = await LocateTvAsync(tv, int.MaxValue);
        var connected = host != null && (await App.TvAdbClient.ConnectAsync(host, tv.Port)).IsSuccess;
        button.Content = "Reconnect";
        button.IsEnabled = true;

        if (!connected)
        {
            // Not found or refused: ask for the address, as before.
            var dialog = new ReconnectTvWindow(App.TvAdbClient, tv.Host, tv.Port);
            if (dialog.ShowDialog() != true) return;
            host = dialog.NewHost;
        }

        if (FindSavedTv(tv.Host, tv.Port) is { } stored) MoveTv(stored, host!, tv.Port);
        await SaveTvMacAsync(host!, tv.Port);
        RefreshSavedTvs();
    }

    private void OnApkTargetTvClick(object sender, RoutedEventArgs e) => ApkTarget = ApkInstallTarget.Tv;
    private void OnApkTargetPhoneClick(object sender, RoutedEventArgs e) => ApkTarget = ApkInstallTarget.Phone;

    /// <summary>Scans the LAN for TVs with ADB open (mirrors the phone app's own "Add TV" flow) and, on success, saves + connects the picked one - covers both a genuinely new TV and a saved one whose IP quietly changed (DHCP reassignment), without having to Forget + re-add by hand.</summary>
    private void OnAddTvClick(object sender, RoutedEventArgs e)
    {
        var dialog = new AddTvWindow(App.TvAdbClient);
        if (dialog.ShowDialog() != true) return;

        var settings = App.SettingsStore.Settings;
        settings.SavedTvs.RemoveAll(t => t.Host == dialog.TvHost && t.Port == dialog.TvPort);
        settings.SavedTvs.Add(new SavedTv { Name = dialog.TvName, Host = dialog.TvHost, Port = dialog.TvPort });
        App.SettingsStore.Save();
        _ = SaveTvMacAsync(dialog.TvHost, dialog.TvPort);

        RefreshSavedTvs();
    }

    private async void OnScreenViewClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not SavedTv tv) return;
        ScreenViewError = null;

        var result = await ScrcpyLauncher.LaunchAsync(tv.Host, tv.Port);
        if (result.IsSuccess) return;
        ScreenViewError = result.ErrorMessage;
    }

    private void OnPhoneScreenViewClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not AdbDevice device) return;
        ScreenViewError = null;

        var result = ScrcpyLauncher.LaunchBySerialAsync(device.Serial);
        if (result.IsSuccess) return;
        ScreenViewError = result.ErrorMessage;
    }

    private async void OnRefreshPhoneScreenDevicesClick(object sender, RoutedEventArgs e) => await RefreshPhoneScreenDevicesAsync();

    private async void OnNavScreenViewChecked(object sender, RoutedEventArgs e) => await RefreshPhoneScreenDevicesAsync();

    private async void OnNavRemoteChecked(object sender, RoutedEventArgs e)
    {
        if (!App.TvAdbClient.IsConnected) return;
        StartPlaybackModeTracking();
        await CheckCursorCompanionAsync();
        await RefreshRemoteAppsAsync();
        if (IsCursorReady) await App.TvCursorBridge.ShowAsync();
    }

    /// <summary>Hides the on-screen cursor overlay when leaving the Remote tab for another nav item - matches the phone app's behavior of not leaving the cursor visible once you're no longer looking at a touchpad to drive it.</summary>
    private async void OnNavRemoteUnchecked(object sender, RoutedEventArgs e)
    {
        StopPlaybackModeTracking();
        if (IsCursorReady) await App.TvCursorBridge.HideAsync();
    }

    /// <summary>
    /// Starts following the TV's playback state, IF auto-detection is turned
    /// on in Settings. It ships off by default, because it is only as good as
    /// what the TV reports and at least one real TV reports badly.
    ///
    /// Measured on a Sony Bravia (see TvAdbClient.IsMediaPlayingAsync): the
    /// set's own HDMI-input session sits in STATE_PLAYING permanently with
    /// position=-1, and a video playing through that input looks IDENTICAL in
    /// the dump to nothing playing at all. On that TV no reading of
    /// media_session can tell the two apart, so any automatic mode switch is
    /// a coin flip. Other TVs, where apps register their own sessions with a
    /// real position, are detected correctly - hence a setting rather than
    /// deleting the feature.
    ///
    /// The manual toggle (V, or the strip) is the reliable path and remains
    /// the default. A manual choice also wins for the rest of the visit, so
    /// auto-detection can never undo a deliberate press.
    /// </summary>
    private void StartPlaybackModeTracking()
    {
        _arrowModeManuallySet = false;
        if (!App.SettingsStore.Settings.AutoDetectArrowMode) return;

        _ = RefreshArrowModeFromPlaybackAsync();

        if (_playbackModeTimer is null)
        {
            _playbackModeTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(3),
            };
            _playbackModeTimer.Tick += async (_, _) => await RefreshArrowModeFromPlaybackAsync();
        }
        _playbackModeTimer.Start();
    }

    private void StopPlaybackModeTracking() => _playbackModeTimer?.Stop();

    private async Task RefreshArrowModeFromPlaybackAsync()
    {
        if (_arrowModeManuallySet) return;
        if (!App.TvAdbClient.IsConnected) return;

        var playing = await App.TvAdbClient.IsMediaPlayingAsync();
        // Null means the state couldn't be read - leave the current mode
        // alone rather than guessing from a failed command.
        if (playing is null) return;
        if (_arrowModeManuallySet) return;

        RemoteKeyboard.ArrowMode = playing.Value ? RemoteArrowMode.Media : RemoteArrowMode.Navigate;
    }

    /// <summary>
    /// Window-level key handling for the Remote tab. Lives on the window
    /// rather than a focusable panel so the shortcuts work wherever focus
    /// happens to sit, without the user having to click the remote first.
    ///
    /// Three guards before any key is treated as a remote command:
    /// the Remote tab must be open, a TV must be connected, and focus must
    /// not be in a text box - otherwise typing a device name or a TV search
    /// would fire keyevents at the TV instead of entering text.
    /// </summary>
    private void OnWindowPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (!IsRemoteKeyboardActive()) return;

        // Modifier combinations belong to the app's own shortcuts (Ctrl+L to
        // jump to the text box, and anything added later), not the TV.
        if (System.Windows.Input.Keyboard.Modifiers.HasFlag(System.Windows.Input.ModifierKeys.Control)
            || System.Windows.Input.Keyboard.Modifiers.HasFlag(System.Windows.Input.ModifierKeys.Alt))
        {
            if (e.Key == System.Windows.Input.Key.L
                && System.Windows.Input.Keyboard.Modifiers.HasFlag(System.Windows.Input.ModifierKeys.Control))
            {
                TvTextBox.Focus();
                e.Handled = true;
            }
            return;
        }

        var wasManualToggle = e.Key == System.Windows.Input.Key.V;
        if (RemoteKeyboard.HandleKeyDown(e.Key, e.IsRepeat))
        {
            if (wasManualToggle && !e.IsRepeat) _arrowModeManuallySet = true;
            // Marks arrow/Enter/Space as handled so WPF doesn't also use them
            // to move focus around the tab order while they're driving the TV.
            e.Handled = true;
        }
    }

    private void OnWindowPreviewKeyUp(object sender, System.Windows.Input.KeyEventArgs e)
    {
        RemoteKeyboard.NotifyKeyUp(e.Key);
    }

    /// <summary>
    /// True only when key presses should be routed to the TV: the Remote tab
    /// open, a TV connected, and focus outside any text entry control.
    /// </summary>
    private bool IsRemoteKeyboardActive()
    {
        if (NavRemote.IsChecked != true) return false;
        if (!App.TvAdbClient.IsConnected) return false;
        return System.Windows.Input.Keyboard.FocusedElement is not System.Windows.Controls.TextBox;
    }

    private void OnArrowModeToggleClick(object sender, RoutedEventArgs e)
    {
        RemoteKeyboard.ToggleArrowMode();
        _arrowModeManuallySet = true;
    }

    private void OnShowShortcutsClick(object sender, RoutedEventArgs e)
    {
        ShortcutsOverlay.Visibility = Visibility.Visible;
    }

    private void OnHideShortcutsClick(object sender, RoutedEventArgs e)
    {
        ShortcutsOverlay.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// Mirrors the text box to the TV as it's typed, the same approach the
    /// phone's RemoteViewModel uses: diff against what was last sent and push
    /// only the difference (appended characters via `input text`, removed
    /// ones via repeated DEL) rather than retyping the whole string on every
    /// keystroke. Debounced so a fast typist produces one round trip instead
    /// of one per character.
    /// </summary>
    private string _lastSentTvText = "";
    private System.Windows.Threading.DispatcherTimer? _tvTextDebounce;

    private void OnTvTextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        _tvTextDebounce ??= CreateTvTextDebounceTimer();
        _tvTextDebounce.Stop();
        _tvTextDebounce.Start();
    }

    private System.Windows.Threading.DispatcherTimer CreateTvTextDebounceTimer()
    {
        var timer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(120),
        };
        timer.Tick += async (_, _) =>
        {
            timer.Stop();
            await SyncTvTextAsync(TvTextBox.Text);
        };
        return timer;
    }

    private async Task SyncTvTextAsync(string newText)
    {
        if (newText == _lastSentTvText) return;

        var sharedPrefixLength = 0;
        while (sharedPrefixLength < newText.Length
               && sharedPrefixLength < _lastSentTvText.Length
               && newText[sharedPrefixLength] == _lastSentTvText[sharedPrefixLength])
        {
            sharedPrefixLength++;
        }

        var toDelete = _lastSentTvText.Length - sharedPrefixLength;
        var toAppend = newText[sharedPrefixLength..];

        // Set before awaiting: a keystroke landing mid-send would otherwise
        // diff against the pre-send value and resend characters already on
        // their way to the TV.
        _lastSentTvText = newText;

        for (var i = 0; i < toDelete; i++)
        {
            await App.TvAdbClient.SendKeyEventAsync(AndroidKeyCode.Del);
        }
        if (toAppend.Length > 0)
        {
            var result = await App.TvAdbClient.SendTextAsync(toAppend);
            if (!result.IsSuccess) RemoteActionError = result.ErrorMessage;
        }
    }

    /// <summary>
    /// Backspace in an already-empty box still has work to do: the TV's own
    /// field may hold text from before this box was opened, which the local
    /// box knows nothing about. Sending a raw DEL keeps backspace clearing
    /// the TV regardless of what's displayed here - same fix the phone app
    /// carries for the same reason.
    /// </summary>
    private async void OnTvTextBoxPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape)
        {
            // Moving focus to a non-TextBox element is what re-arms the
            // shortcuts: IsRemoteKeyboardActive suspends them whenever a
            // TextBox holds focus, and Keyboard.ClearFocus() alone leaves
            // the TextBox focused at the WPF level, so the shortcuts would
            // stay off.
            TvTextFocusAnchor.Focus();
            e.Handled = true;
            return;
        }

        if (e.Key == System.Windows.Input.Key.Back && TvTextBox.Text.Length == 0)
        {
            e.Handled = true;
            await App.TvAdbClient.SendKeyEventAsync(AndroidKeyCode.Del);
        }
    }

    private void OnClearTvTextClick(object sender, RoutedEventArgs e)
    {
        _tvTextDebounce?.Stop();
        TvTextBox.Clear();
        // Only the local box is cleared: the TV keeps whatever was typed,
        // which is the point - you type a search, it lands on the TV, and
        // this box resets for the next one.
        _lastSentTvText = "";
    }

    /// <summary>
    /// Checked once per Remote tab visit (cheap - a single `pm list
    /// packages` call) rather than cached across the session, so
    /// installing TV Bridge Cursor from the phone mid-session and coming
    /// back to this tab picks it up without needing to reconnect.
    /// </summary>
    private async Task CheckCursorCompanionAsync()
    {
        var installed = await App.TvAdbClient.IsCursorCompanionInstalledAsync();
        IsCursorCompanionInstalled = installed;
        if (installed)
        {
            await App.TvAdbClient.EnsureCursorAccessibilityEnabledAsync();
        }
    }

    private async void OnRefreshRemoteAppsClick(object sender, RoutedEventArgs e) => await RefreshRemoteAppsAsync();

    /// <summary>
    /// Prefers the TV companion app's LIST_APPS (real PackageManager labels,
    /// same as the phone shows) when cursor mode is set up; falls back to
    /// plain `pm list packages` + a guessed label otherwise, so the Apps tab
    /// still works without requiring TV Bridge Cursor - just with uglier
    /// names ("Android", "Api") for anything the guess heuristic can't parse.
    /// </summary>
    private async Task RefreshRemoteAppsAsync()
    {
        RemoteApps.Clear();
        if (IsCursorReady)
        {
            var apps = await App.TvCursorBridge.ListAppsAsync();
            foreach (var app in apps) RemoteApps.Add(new InstalledApp { PackageName = app.PackageName, Label = app.Label });
            return;
        }

        var result = await App.TvAdbClient.ListLaunchableAppsAsync();
        if (!result.IsSuccess)
        {
            RemoteActionError = result.ErrorMessage;
            return;
        }
        foreach (var app in result.Value!) RemoteApps.Add(app);
    }

    private async void OnRemoteAppClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not InstalledApp app) return;
        RemoteActionError = null;
        if (IsCursorReady)
        {
            await App.TvCursorBridge.LaunchAppAsync(app.PackageName);
            return;
        }
        var result = await App.TvAdbClient.LaunchAppAsync(app.PackageName);
        if (!result.IsSuccess) RemoteActionError = result.ErrorMessage;
    }

    private async Task SendRemoteKeyEventAsync(int code)
    {
        RemoteActionError = null;
        var result = await App.TvAdbClient.SendKeyEventAsync(code);
        if (!result.IsSuccess) RemoteActionError = result.ErrorMessage;
    }

    private async void OnRemoteHomeClick(object sender, RoutedEventArgs e) => await SendRemoteKeyEventAsync(AndroidKeyCode.Home);
    private async void OnRemotePowerClick(object sender, RoutedEventArgs e) => await SendRemoteKeyEventAsync(AndroidKeyCode.Power);
    private async void OnRemoteInputClick(object sender, RoutedEventArgs e) => await SendRemoteKeyEventAsync(AndroidKeyCode.TvInput);
    private async void OnRemoteBackClick(object sender, RoutedEventArgs e) => await SendRemoteKeyEventAsync(AndroidKeyCode.Back);

    // Absolute positioning: the touchpad box maps 1:1 onto the TV's screen,
    // so plain hover (no button held) moves the cursor exactly like a real
    // trackpad's absolute mode - mouse position within the box IS the
    // fractional position on the TV. A relative-delta version (MOVE dx dy)
    // was tried first but fought the natural "reposition the mouse to start
    // another sweep" motion, since every hover move - including that
    // reposition - sent a delta. Needs the companion app's MOVE_TO command.
    private async void OnTouchpadMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        var element = (FrameworkElement)sender;
        var position = e.GetPosition(element);
        if (element.ActualWidth <= 0 || element.ActualHeight <= 0) return;

        var xFraction = (float)(position.X / element.ActualWidth);
        var yFraction = (float)(position.Y / element.ActualHeight);
        await App.TvCursorBridge.MoveToAsync(xFraction, yFraction);
    }

    private async void OnTouchpadMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        await App.TvCursorBridge.ClickAsync();
    }

    private async void OnRemoteTvSettingsClick(object sender, RoutedEventArgs e)
    {
        RemoteActionError = null;
        var result = await App.TvAdbClient.OpenTvSettingsAsync();
        if (!result.IsSuccess) RemoteActionError = result.ErrorMessage;
    }

    private async void OnRemoteDpadUpClick(object sender, RoutedEventArgs e) => await SendRemoteKeyEventAsync(AndroidKeyCode.DpadUp);
    private async void OnRemoteDpadDownClick(object sender, RoutedEventArgs e) => await SendRemoteKeyEventAsync(AndroidKeyCode.DpadDown);
    private async void OnRemoteDpadLeftClick(object sender, RoutedEventArgs e) => await SendRemoteKeyEventAsync(AndroidKeyCode.DpadLeft);
    private async void OnRemoteDpadRightClick(object sender, RoutedEventArgs e) => await SendRemoteKeyEventAsync(AndroidKeyCode.DpadRight);
    private async void OnRemoteDpadCenterClick(object sender, RoutedEventArgs e) => await SendRemoteKeyEventAsync(AndroidKeyCode.DpadCenter);

    private async void OnRemoteVolumeUpClick(object sender, RoutedEventArgs e) => await SendRemoteKeyEventAsync(AndroidKeyCode.VolumeUp);
    private async void OnRemoteVolumeDownClick(object sender, RoutedEventArgs e) => await SendRemoteKeyEventAsync(AndroidKeyCode.VolumeDown);
    private async void OnRemoteMuteClick(object sender, RoutedEventArgs e) => await SendRemoteKeyEventAsync(AndroidKeyCode.VolumeMute);

    private async void OnRemoteRewindClick(object sender, RoutedEventArgs e) => await SendRemoteKeyEventAsync(AndroidKeyCode.MediaRewind);
    private async void OnRemotePlayPauseClick(object sender, RoutedEventArgs e) => await SendRemoteKeyEventAsync(AndroidKeyCode.MediaPlayPause);
    private async void OnRemoteFastForwardClick(object sender, RoutedEventArgs e) => await SendRemoteKeyEventAsync(AndroidKeyCode.MediaFastForward);

    private async Task RefreshPhoneScreenDevicesAsync()
    {
        var devices = await AdbDeviceLister.ListAsync();
        // Exclude anything matching a saved TV's host:port serial - that's
        // the TV tab's list already, not a phone. Anything left over (USB or
        // wireless-debugging serial) is assumed to be a phone.
        var tvSerials = App.SettingsStore.Settings.SavedTvs.Select(tv => $"{tv.Host}:{tv.Port}").ToHashSet();
        var names = App.SettingsStore.Settings.ScreenViewPhoneNames;
        PhoneScreenDevices.Clear();
        foreach (var device in devices.Where(d => !tvSerials.Contains(d.Serial)))
        {
            if (names.TryGetValue(device.Model, out var customName)) device.CustomName = customName;
            PhoneScreenDevices.Add(device);
        }
    }

    private void OnRenamePhoneScreenDeviceClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not AdbDevice device) return;

        var dialog = new RenameDeviceWindow(device.DisplayName);
        if (dialog.ShowDialog() != true) return;

        device.CustomName = dialog.NewName;
        App.SettingsStore.Settings.ScreenViewPhoneNames[device.Model] = dialog.NewName;
        App.SettingsStore.Save();
    }

    private void OnTvSectionForgetClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not SavedTv tv) return;
        if (tv.IsConnected)
        {
            App.TvAdbClient.Disconnect();
            TvFiles.Clear();
            TvConnectPanel.Visibility = Visibility.Visible;
            TvBrowserPanel.Visibility = Visibility.Collapsed;
            TvStatusText.Text = "";
        }
        App.SettingsStore.Settings.SavedTvs.RemoveAll(t => t.Host == tv.Host && t.Port == tv.Port);
        App.SettingsStore.Save();
        RefreshSavedTvs();
    }

    // Auto-collapses the nav a few seconds after it's opened, or immediately
    // on the first click into the content area - keeps the window's width
    // available for whatever tab you're actually using instead of the nav
    // rail sitting open indefinitely once you're done picking a page.
    private static readonly TimeSpan NavAutoCollapseDelay = TimeSpan.FromSeconds(3);
    private System.Windows.Threading.DispatcherTimer? _navAutoCollapseTimer;

    private void OnNavToggleClick(object sender, RoutedEventArgs e)
    {
        var collapsed = NavColumn.Width.Value == 0;
        SetNavCollapsed(!collapsed);
    }

    private void SetNavCollapsed(bool collapsed)
    {
        NavColumn.Width = new GridLength(collapsed ? 0 : 150);
        NavPanel.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        NavDivider.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        _navAutoCollapseTimer?.Stop();

        if (!collapsed)
        {
            _navAutoCollapseTimer ??= new System.Windows.Threading.DispatcherTimer { Interval = NavAutoCollapseDelay };
            _navAutoCollapseTimer.Tick -= OnNavAutoCollapseTick;
            _navAutoCollapseTimer.Tick += OnNavAutoCollapseTick;
            _navAutoCollapseTimer.Start();
        }
    }

    private void OnNavAutoCollapseTick(object? sender, EventArgs e)
    {
        _navAutoCollapseTimer!.Stop();
        SetNavCollapsed(true);
    }

    /// <summary>Collapses the nav immediately on the first click anywhere in the content area, rather than waiting out the auto-collapse timer, matching "clicking the page area shrinks it right away".</summary>
    private void OnContentAreaPreviewMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (NavColumn.Width.Value > 0) SetNavCollapsed(true);
    }

    private void OnPickApkClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "Android package (*.apk)|*.apk", Multiselect = true };
        if (dialog.ShowDialog() != true) return;
        AddApksToQueue(dialog.FileNames);
    }

    private void OnApkDropZoneDragEnter(object sender, System.Windows.DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)) return;
        ApkDropZone.Style = (Style)FindResource("ApkDropZoneHover");
    }

    private void OnApkDropZoneDragLeave(object sender, System.Windows.DragEventArgs e)
    {
        ApkDropZone.Style = (Style)FindResource("ApkDropZoneIdle");
    }

    private void OnApkDropZoneDrop(object sender, System.Windows.DragEventArgs e)
    {
        ApkDropZone.Style = (Style)FindResource("ApkDropZoneIdle");
        if (e.Data.GetData(System.Windows.DataFormats.FileDrop) is not string[] paths) return;
        AddApksToQueue(paths);
    }

    /// <summary>
    /// Shared entry point for both "Choose APK…" and drag-drop - filters to
    /// .apk files that actually exist (a drop can include non-APK files,
    /// e.g. dropping a whole folder's worth of mixed content), adds each as
    /// a new ApkQueueItem, and always lands on the Confirming stage next so
    /// nothing installs without the review step - even a single dropped file
    /// stops here first, matching the single-file confirm design.
    /// </summary>
    private void AddApksToQueue(IEnumerable<string> paths)
    {
        var apks = paths.Where(p => File.Exists(p) && Path.GetExtension(p).Equals(".apk", StringComparison.OrdinalIgnoreCase));
        var items = apks.Select(path => new ApkQueueItem(path)).ToList();
        // Drop the finished run first, or its APKs would be installed again.
        if (items.Count > 0 && IsApkDone) ResetApkQueue();
        foreach (var item in items) ApkQueue.Add(item);
        // A running queue picks the new items up by itself, no second Install click.
        if (ApkQueue.Count > 0 && !IsApkInstalling) ApkStage = ApkPageStage.Confirming;
        OnPropertyChanged(nameof(ApkInstallButtonLabel));
    }

    private void OnApkQueueRemoveClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ApkQueueItem item) return;
        ApkQueue.Remove(item);
        if (ApkQueue.Count == 0) ApkStage = ApkPageStage.DropZone;
        OnPropertyChanged(nameof(ApkInstallButtonLabel));
    }

    private void OnApkQueueCancelClick(object sender, RoutedEventArgs e) => ResetApkQueue();

    private void OnApkResultCloseClick(object sender, RoutedEventArgs e) => ResetApkQueue();

    private void ResetApkQueue()
    {
        ApkQueue.Clear();
        ApkStage = ApkPageStage.DropZone;
    }

    /// <summary>
    /// Installs every queued APK strictly one at a time - a failure on one
    /// item doesn't stop the rest of the queue, it's just marked Failed and
    /// the loop continues. Branches on ApkTarget: TV goes through
    /// TvAdbClient's own ADB connection (AdvancedSharpAdbClient, with real
    /// per-chunk upload progress); Phone pushes over the same clipboard-
    /// bridge protocol as Copy-to-PC (ClipboardWatcher.PushApkAsync), not
    /// ADB - ADB wireless debugging drops its session whenever the phone
    /// sleeps and needs a fresh pairing code typed in by hand to reconnect,
    /// which made "install an updated APK" unreliable for something that
    /// should be routine. This protocol instead self-heals the phone's IP
    /// the same way Copy-to-PC already does.
    /// </summary>
    private async void OnApkQueueInstallClick(object sender, RoutedEventArgs e)
    {
        if (ApkTarget == ApkInstallTarget.Phone && SelectedInstallApkPhone == null)
        {
            AppDialog.ShowInfo("No paired phone found. Open the app on your phone and pair it from PC Sync first.", "Install APK");
            return;
        }

        // Fixed for the whole run, even if the TV/Phone toggle is clicked mid-install.
        var target = ApkTarget;
        var phone = SelectedInstallApkPhone;

        ApkStage = ApkPageStage.Installing;
        ApkInstalledCount = 0;
        ApkFailedCount = 0;

        // Not a foreach: the queue can gain or lose waiting items mid-run.
        while (ApkQueue.FirstOrDefault(i => i.IsPending) is { } item)
        {
            item.Status = ApkQueueItemStatus.Installing;
            item.Progress = 0;
            item.StatusText = "Uploading…";

            Result<Unit> result;
            if (target == ApkInstallTarget.Tv)
            {
                result = await App.TvAdbClient.InstallApkAsync(item.LocalPath, args =>
                {
                    Dispatcher.Invoke(() =>
                    {
                        item.Progress = args.UploadProgress;
                        item.StatusText = args.State switch
                        {
                            AdvancedSharpAdbClient.Models.PackageInstallProgressState.Preparing => "Preparing…",
                            AdvancedSharpAdbClient.Models.PackageInstallProgressState.Uploading => $"Uploading… {args.UploadProgress:0}%",
                            AdvancedSharpAdbClient.Models.PackageInstallProgressState.Installing => "Installing on TV…",
                            AdvancedSharpAdbClient.Models.PackageInstallProgressState.PostInstall => "Finishing up…",
                            _ => item.StatusText,
                        };
                    });
                });
            }
            else
            {
                item.StatusText = "Sending to phone…";
                result = await App.Watcher.PushApkAsync(phone!, item.LocalPath, progress =>
                {
                    Dispatcher.Invoke(() =>
                    {
                        item.Progress = progress;
                        item.StatusText = $"Sending to phone… {progress:0}%";
                    });
                });
            }

            if (result.IsSuccess)
            {
                item.Status = ApkQueueItemStatus.Installed;
                item.StatusText = target == ApkInstallTarget.Tv ? "Installed" : "Sent — check your phone to finish installing";
                ApkInstalledCount++;
            }
            else
            {
                item.Status = ApkQueueItemStatus.Failed;
                item.StatusText = $"Failed — {result.ErrorMessage}";
                ApkFailedCount++;
            }
        }

        // A phone push only delivers the file, the install is confirmed on the phone.
        var count = ApkFailedCount > 0 ? $"{ApkInstalledCount} of {ApkQueue.Count} " : "";
        var action = target == ApkInstallTarget.Tv ? "installed on TV" : $"sent to {phone!.DeviceName}";
        ApkResultTitle = count.Length > 0 ? count + action : char.ToUpper(action[0]) + action[1..];
        ShowApkPhoneNote = target == ApkInstallTarget.Phone && ApkInstalledCount > 0;

        ApkStage = ApkPageStage.Done;
    }

    private void OnClearAllClick(object sender, RoutedEventArgs e)
    {
        App.HistoryStore.Clear();
    }

    /// <summary>Home screen cards are just shortcuts into the same nav RadioButtons the drawer uses - each card's Tag is bound to its target RadioButton by name, so clicking it is equivalent to clicking that drawer item.</summary>
    private void OnHomeCardClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is System.Windows.Controls.RadioButton target) target.IsChecked = true;
    }

    private void OnHomeButtonClick(object sender, RoutedEventArgs e)
    {
        NavHome.IsChecked = true;
    }

    private void OnCancelTransferClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not PcTransfer transfer) return;
        App.TransferManager.Cancel(transfer.Id);
    }

    private void OnClearSentTransfersClick(object sender, RoutedEventArgs e)
    {
        App.TransferManager.ClearSent();
    }

    private void OnClearReceivedTransfersClick(object sender, RoutedEventArgs e)
    {
        App.TransferManager.ClearReceived();
    }

    private void OnHistoryImageClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ClipboardHistoryItem item) return;
        if (item.ImageFilePath == null || !File.Exists(item.ImageFilePath)) return;
        new ImagePreviewWindow(item.ImageFilePath).Show();
    }

    private void OnRecopyClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ClipboardHistoryItem item) return;
        if (item.Type == ClipboardItemType.Text && item.Text != null)
        {
            System.Windows.Clipboard.SetText(item.Text);
        }
        else if (item.Type == ClipboardItemType.Image && item.ImageFilePath != null && File.Exists(item.ImageFilePath))
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(item.ImageFilePath);
            bitmap.EndInit();
            System.Windows.Clipboard.SetImage(bitmap);
        }
        else if (item.Type == ClipboardItemType.File && item.FilePath != null && File.Exists(item.FilePath))
        {
            var files = new System.Collections.Specialized.StringCollection();
            files.Add(item.FilePath);
            System.Windows.Clipboard.SetFileDropList(files);
        }
    }

    private void OnDeleteItemClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is ClipboardHistoryItem item) App.HistoryStore.Remove(item);
    }

    private void OnOpenFileClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ClipboardHistoryItem item) return;
        OpenFile(item.FilePath);
    }

    private void OnShowInFolderClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ClipboardHistoryItem item) return;
        ShowInFolder(item.FilePath);
    }

    private void OnOpenTransferFileClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not PcTransfer transfer) return;
        OpenFile(transfer.FilePath);
    }

    private void OnShowTransferFileInFolderClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not PcTransfer transfer) return;
        ShowInFolder(transfer.FilePath);
    }

    /// <summary>Hands off to whatever app Windows has associated with this file's extension - same as double-clicking it in Explorer.</summary>
    private static void OpenFile(string? filePath)
    {
        if (filePath == null || !File.Exists(filePath)) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(filePath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppDialog.ShowInfo($"Couldn't open the file: {ex.Message}", "Open failed");
        }
    }

    /// <summary>Opens Explorer with the file pre-selected in its containing folder.</summary>
    private static void ShowInFolder(string? filePath)
    {
        if (filePath == null || !File.Exists(filePath)) return;
        try
        {
            System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{filePath}\"");
        }
        catch (Exception ex)
        {
            AppDialog.ShowInfo($"Couldn't open the folder: {ex.Message}", "Open failed");
        }
    }

    private void OnRemoveDeviceClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not PairedDevice device) return;
        App.SettingsStore.Settings.PairedDevices.RemoveAll(d => d.Id == device.Id);
        App.SettingsStore.Save();
        PairedDevices.Remove(device);
    }

    private void OnRenameDeviceClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not PairedDevice device) return;

        var dialog = new RenameDeviceWindow(device.DeviceName);
        if (dialog.ShowDialog() != true) return;

        var stored = App.SettingsStore.Settings.PairedDevices.FirstOrDefault(d => d.Id == device.Id);
        if (stored == null) return;
        stored.DeviceName = dialog.NewName;
        App.SettingsStore.Save();
        RefreshPairedDevices();
    }

    private void OnTogglePrimaryClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not PairedDevice device) return;

        // Only one paired phone can be primary at a time - it's the single
        // target for this PC's own clipboard-watcher pushes.
        var makingPrimary = !device.IsPrimary;
        foreach (var stored in App.SettingsStore.Settings.PairedDevices)
        {
            stored.IsPrimary = makingPrimary && stored.Id == device.Id;
        }
        App.SettingsStore.Save();
        RefreshPairedDevices();
    }

    /// <summary>
    /// Restarts the local ClipboardServer (in case it's wedged) and sends a
    /// no-op ping to this specific phone, reporting success/failure. There's
    /// no persistent socket to "reconnect" in this protocol (every push opens
    /// a fresh connection) - this just verifies PC -> phone reachability
    /// right now and gives the local listener a clean restart along the way.
    /// </summary>
    private async void OnReconnectPhoneClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not PairedDevice device) return;
        var button = sender as System.Windows.Controls.Button;
        if (button != null) button.IsEnabled = false;

        App.Server.Restart();
        var reachable = await App.Watcher.PingAsync(device, searchWholeNetwork: true);
        RefreshPairedDevices();

        if (button != null) button.IsEnabled = true;
        AppDialog.ShowInfo(
            reachable ? $"Reconnected - {device.DeviceName} is at {device.IpAddress}." : $"Couldn't reach {device.DeviceName}. Make sure its app is open and on the same Wi-Fi.",
            "Reconnect");
    }

    private void OnSaveSettingsClick(object sender, RoutedEventArgs e)
    {
        var settings = App.SettingsStore.Settings;

        if (!int.TryParse(PortBox.Text, out var port) || port is < 1 or > 65535)
        {
            AppDialog.ShowInfo("Port must be a number between 1 and 65535.", "Invalid port");
            return;
        }
        if (!int.TryParse(MaxHistoryBox.Text, out var maxHistory) || maxHistory < 1)
        {
            AppDialog.ShowInfo("Max history items must be a positive number.", "Invalid value");
            return;
        }

        var portChanged = settings.Port != port;

        settings.DeviceName = DeviceNameBox.Text.Trim() is { Length: > 0 } name ? name : Environment.MachineName;
        settings.Port = port;
        settings.MaxHistoryItems = maxHistory;
        settings.LaunchAtStartup = LaunchAtStartupCheck.IsChecked == true;
        settings.AutoSendImagesToPhone = AutoSendImagesCheck.IsChecked == true;
        settings.SendImagesAsFileToPhone = SendImagesAsFileCheck.IsChecked == true;
        settings.AutoSendTextToPhone = AutoSendTextCheck.IsChecked == true;
        settings.AutoSendFilesToPhone = AutoSendFilesCheck.IsChecked == true;
        settings.AutoSendFoldersToPhone = AutoSendFoldersCheck.IsChecked == true;
        settings.AutoDetectArrowMode = AutoDetectArrowModeCheck.IsChecked == true;
        settings.ReceiveFilesFromPhone = ReceiveFilesCheck.IsChecked == true;
        settings.ReceivedFilesFolder = string.IsNullOrWhiteSpace(ReceivedFilesFolderBox.Text) ? null : ReceivedFilesFolderBox.Text;
        App.SettingsStore.Save();

        StartupRegistration.Apply(settings.LaunchAtStartup);
        if (portChanged) App.Server.Restart();

        AppDialog.ShowInfo("Settings saved.");
    }

    private async void OnTvConnectClick(object sender, RoutedEventArgs e)
    {
        var host = TvHostBox.Text.Trim();
        if (host.Length == 0)
        {
            AppDialog.ShowInfo("Enter the TV's IP address.", "Missing host");
            return;
        }
        if (!int.TryParse(TvPortBox.Text, out var port) || port is < 1 or > 65535)
        {
            AppDialog.ShowInfo("Port must be a number between 1 and 65535.", "Invalid port");
            return;
        }

        TvConnectButton.IsEnabled = false;
        TvStatusText.Text = "Connecting… accept the prompt on your TV if this is the first time.";
        var result = await App.TvAdbClient.ConnectAsync(host, port);
        TvConnectButton.IsEnabled = true;

        if (!result.IsSuccess)
        {
            TvStatusText.Text = $"Connection failed: {result.ErrorMessage}";
            return;
        }

        RememberTv(host, port);
        await SaveTvMacAsync(host, port);

        TvStatusText.Text = "Connected.";
        TvConnectPanel.Visibility = Visibility.Collapsed;
        TvBrowserPanel.Visibility = Visibility.Visible;
        _tvCurrentPath = TvRootPath;
        ApplyTvViewMode();
        RefreshSavedTvs();
        await RefreshTvFilesAsync();
    }

    /// <summary>
    /// Moves this TV to the end of SavedTvs (most-recently-used), so a
    /// silent reconnect at next startup targets whichever TV was actually
    /// used last, not just whichever was added first.
    /// </summary>
    private void RememberTv(string host, int port)
    {
        var settings = App.SettingsStore.Settings;
        var tv = FindSavedTv(host, port) ?? new SavedTv { Name = host, Host = host, Port = port };
        settings.SavedTvs.Remove(tv);
        settings.SavedTvs.Add(tv);
        App.SettingsStore.Save();
    }

    private void OnTvConnectNewClick(object sender, RoutedEventArgs e)
    {
        App.TvAdbClient.Disconnect();
        TvFiles.Clear();
        TvHostBox.Text = "";
        TvPortBox.Text = "5555";
        TvConnectPanel.Visibility = Visibility.Visible;
        TvBrowserPanel.Visibility = Visibility.Collapsed;
        TvStatusText.Text = "";
        RefreshSavedTvs();
    }

    /// <summary>
    /// Two-phase: if a cached listing exists for this (host, path), show it
    /// immediately - no ADB round-trip wait, and since thumbnails are
    /// already disk-cached separately (TvAdbClient.GetThumbnailAsync), those
    /// pop in instantly too. Then a real `ls` always runs in the background
    /// and reconciles TvFiles against whatever's actually on the TV now
    /// (added/removed/changed files), so the cached view self-corrects
    /// rather than being trusted forever. skipCache forces straight to the
    /// live fetch, used by the manual refresh button.
    /// </summary>
    private async Task RefreshTvFilesAsync(bool skipCache = false)
    {
        UpdateTvBreadcrumbs();
        var host = App.TvAdbClient.ConnectedHost;
        var path = _tvCurrentPath;

        var usedCache = false;
        if (!skipCache && host != null)
        {
            var cached = TvListingCacheStore.TryLoad(host, path);
            if (cached != null)
            {
                ApplyTvFileList(cached);
                usedCache = true;
                // Yield back to the dispatcher so the cached view actually
                // paints before the live fetch below starts - without this,
                // ListAsync's synchronous setup work (building the ADB
                // command, etc.) runs in the same UI-thread turn as the
                // cache render above, and WPF never gets a chance to draw
                // in between. The two then look like one blocking action
                // ("refresh happens before it shows") even though the cache
                // render itself was already instant.
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Render);
            }
        }

        IsTvRefreshing = true;
        try
        {
            var result = await App.TvAdbClient.ListAsync(path);
            if (path != _tvCurrentPath) return; // navigated elsewhere while this was in flight
            if (!result.IsSuccess)
            {
                if (!usedCache) AppDialog.ShowInfo($"Couldn't list files: {result.ErrorMessage}", "TV Files");
                return;
            }
            ApplyTvFileList(result.Value!);
            if (host != null) TvListingCacheStore.Save(host, path, result.Value!);
        }
        finally
        {
            IsTvRefreshing = false;
        }
    }

    /// <summary>
    /// Full replace of TvFiles (a fresh listing, cached or live) - sorts in
    /// a plain list first, then populates the ObservableCollection once
    /// already in final order. Clearing/adding one-by-one and then calling
    /// SortTvFiles's in-place Move() afterward (right for reordering an
    /// already-showing list without disturbing it) would instead fire a
    /// CollectionChanged event per Add plus another per out-of-order Move -
    /// for ~20-30 files that's 40-60 incremental layout passes on the
    /// ItemsControl for something that only ever needed to render once.
    /// </summary>
    private void ApplyTvFileList(List<TvFile> files)
    {
        var sorted = SortedTvFileOrder(files);
        TvFiles.ReplaceAll(sorted);
        ApplyTvSortButtonLabel();
        UpdateTvSelectionBar();
        _ = LoadThumbnailsAsync(files);
    }

    private bool _isTvRefreshing;
    public bool IsTvRefreshing
    {
        get => _isTvRefreshing;
        set { _isTvRefreshing = value; OnPropertyChanged(nameof(IsTvRefreshing)); }
    }

    private async void OnTvRefreshClick(object sender, RoutedEventArgs e) => await RefreshTvFilesAsync(skipCache: true);

    /// <summary>
    /// Splits the current path into clickable segments, "/sdcard" itself
    /// shown as "Internal storage" to match the phone app's Files screen
    /// wording rather than the raw path.
    /// </summary>
    private void UpdateTvBreadcrumbs()
    {
        TvUpButton.Visibility = _tvCurrentPath == TvRootPath ? Visibility.Collapsed : Visibility.Visible;
        TvBreadcrumbs.Clear();
        var relative = _tvCurrentPath[TvRootPath.Length..].Trim('/');
        TvBreadcrumbs.Add(new TvBreadcrumb { Label = "Internal storage", Path = TvRootPath });
        if (relative.Length == 0) return;
        var accum = TvRootPath;
        foreach (var segment in relative.Split('/'))
        {
            accum += "/" + segment;
            TvBreadcrumbs.Add(new TvBreadcrumb { Label = segment, Path = accum });
        }
    }

    private async void OnTvBreadcrumbClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not TvBreadcrumb crumb) return;
        if (crumb.Path == _tvCurrentPath) return;
        _tvCurrentPath = crumb.Path;
        ClearTvSelection();
        await RefreshTvFilesAsync();
    }

    /// <summary>
    /// Fire-and-forget per file, not awaited from RefreshTvFilesAsync - the
    /// grid renders immediately with icon placeholders, thumbnails pop in as
    /// each pull completes rather than blocking the whole listing on them.
    /// </summary>
    private async Task LoadThumbnailsAsync(List<TvFile> files)
    {
        foreach (var file in files.Where(f => f.IsImage))
        {
            var path = await App.TvAdbClient.GetThumbnailAsync(file);
            if (path != null) file.ThumbnailPath = path;
        }
    }

    /// <summary>
    /// Clicking "TV Files" in the drawer always returns to the root listing,
    /// same as tapping a bottom-nav tab on the phone resets its own stack -
    /// otherwise leaving mid-browse and coming back via another tab would
    /// silently resume wherever you left off instead of a predictable home.
    /// </summary>
    private async void OnNavTvFilesChecked(object sender, RoutedEventArgs e)
    {
        if (!App.TvAdbClient.IsConnected || _tvCurrentPath == TvRootPath) return;
        _tvCurrentPath = TvRootPath;
        ClearTvSelection();
        await RefreshTvFilesAsync();
    }

    private void OnTvToggleViewModeClick(object sender, RoutedEventArgs e)
    {
        _tvGridView = !_tvGridView;
        ApplyTvViewMode();
    }

    private void ApplyTvViewMode()
    {
        TvGridViewScroll.Visibility = _tvGridView ? Visibility.Visible : Visibility.Collapsed;
        TvListViewScroll.Visibility = _tvGridView ? Visibility.Collapsed : Visibility.Visible;
        TvViewModeButton.Content = _tvGridView ? "List view" : "Grid view";
    }

    /// <summary>
    /// Sort menu for the TV Files grid/list toolbar button - a plain WPF
    /// ContextMenu opened directly via IsOpen, not assigned to the button's
    /// ContextMenu property first (a freshly-assigned ContextMenu isn't done
    /// wiring up its logical parent/placement until the next layout pass, so
    /// IsOpen = true in the same handler that just assigned it can be
    /// silently dropped). This button lives in the static toolbar, not a
    /// per-item card in a just-refreshed list, so it doesn't hit the
    /// first-click-after-refresh issue OnTvCardRightClick's doc describes.
    /// Picking the already-active sort mode again flips its direction
    /// instead of being a no-op.
    /// </summary>
    private void OnTvSortClick(object sender, RoutedEventArgs e)
    {
        var button = (FrameworkElement)sender;
        var menuItemStyle = (Style)FindResource(typeof(System.Windows.Controls.MenuItem));
        var menu = new System.Windows.Controls.ContextMenu
        {
            Style = (Style)FindResource(typeof(System.Windows.Controls.ContextMenu)),
            PlacementTarget = button,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
        };

        void AddOption(string label, TvSortMode mode)
        {
            var item = new System.Windows.Controls.MenuItem { Header = label, Style = menuItemStyle };
            item.Click += (_, _) => SetTvSortMode(mode);
            menu.Items.Add(item);
        }

        AddOption("Name", TvSortMode.Name);
        AddOption("Date modified", TvSortMode.DateModified);
        AddOption("Size", TvSortMode.Size);

        menu.IsOpen = true;
    }

    private void SetTvSortMode(TvSortMode mode)
    {
        if (_tvSortMode == mode)
        {
            _tvSortDescending = !_tvSortDescending;
        }
        else
        {
            _tvSortMode = mode;
            // Date modified's natural "useful" direction is newest-first
            // (new photos/screenshots at the top) - Name/Size default to
            // ascending (A-Z, smallest-first) as before.
            _tvSortDescending = mode == TvSortMode.DateModified;
        }
        SortTvFiles();
    }

    /// <summary>Pure sort-order computation shared by SortTvFiles (in-place re-sort of an already-showing list) and ApplyTvFileList (a fresh listing, sorted before it's ever added to TvFiles).</summary>
    private List<TvFile> SortedTvFileOrder(IEnumerable<TvFile> files)
    {
        IEnumerable<TvFile> ordered = _tvSortMode switch
        {
            TvSortMode.DateModified => _tvSortDescending
                ? files.OrderByDescending(f => f.IsDirectory).ThenByDescending(f => f.ModifiedAt)
                : files.OrderByDescending(f => f.IsDirectory).ThenBy(f => f.ModifiedAt),
            TvSortMode.Size => _tvSortDescending
                ? files.OrderByDescending(f => f.IsDirectory).ThenByDescending(f => f.SizeBytes)
                : files.OrderByDescending(f => f.IsDirectory).ThenBy(f => f.SizeBytes),
            _ => _tvSortDescending
                ? files.OrderByDescending(f => f.IsDirectory).ThenByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase)
                : files.OrderByDescending(f => f.IsDirectory).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase),
        };
        return ordered.ToList();
    }

    /// <summary>
    /// Re-sorts TvFiles in place (directories always first, matching
    /// TvAdbClient.ListAsync's own ordering) rather than replacing the
    /// ObservableCollection instance, so bindings/selection state on
    /// existing items aren't disturbed by the sort itself.
    /// </summary>
    private void SortTvFiles()
    {
        var sorted = SortedTvFileOrder(TvFiles);
        for (var i = 0; i < sorted.Count; i++)
        {
            var currentIndex = TvFiles.IndexOf(sorted[i]);
            if (currentIndex != i) TvFiles.Move(currentIndex, i);
        }

        ApplyTvSortButtonLabel();
    }

    private void ApplyTvSortButtonLabel()
    {
        var label = _tvSortMode switch
        {
            TvSortMode.DateModified => "Date modified",
            TvSortMode.Size => "Size",
            _ => "Name",
        };
        TvSortButton.Content = $"Sort: {label} {(_tvSortDescending ? "↓" : "↑")}";
    }

    /// <summary>
    /// Single click handler for both list and grid cards - navigates into a
    /// folder, opens a file, or (if anything is already selected) toggles
    /// this item's selection instead, matching the phone app's "tap while
    /// selecting" behavior.
    /// </summary>
    private async void OnTvFileClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_tvDidDrag) { _tvDidDrag = false; return; }
        if ((sender as FrameworkElement)?.Tag is not TvFile file) return;

        var modifierHeld = (System.Windows.Input.Keyboard.Modifiers & (System.Windows.Input.ModifierKeys.Control | System.Windows.Input.ModifierKeys.Shift)) != 0;
        if (modifierHeld || TvFiles.Any(f => f.IsSelected))
        {
            ToggleTvSelection(file);
            return;
        }
        if (file.IsDirectory)
        {
            _tvCurrentPath = file.Path;
            ClearTvSelection();
            await RefreshTvFilesAsync();
        }
        else
        {
            await OpenTvFileAsync(file);
        }
    }

    private System.Windows.Point? _tvDragStartPoint;
    private bool _tvDidDrag;
    private bool _tvOutgoingDrag;

    private void OnTvCardPreviewMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // Ignore mouse-downs that originated on a button inside the card -
        // no ButtonBase lives in the card templates today (the old ⋮ menu
        // button was replaced by right-click), but this stays as a guard in
        // case a future per-item button is added, so it doesn't misfire the
        // drag-out flow the same way the old ⋮ button could have.
        if (e.OriginalSource is DependencyObject d && FindAncestor<System.Windows.Controls.Primitives.ButtonBase>(d) != null) return;
        _tvDragStartPoint = e.GetPosition(null);
        _tvDidDrag = false;
    }

    private static T? FindAncestor<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node != null)
        {
            if (node is T match) return match;
            node = System.Windows.Media.VisualTreeHelper.GetParent(node);
        }
        return null;
    }

    /// <summary>
    /// Starts an OS drag-out (to Explorer/Desktop/another app) once the mouse
    /// has moved past WPF's standard drag threshold while the button is held -
    /// folders aren't draggable, only files. DoDragDrop blocks until the drag
    /// completes; _tvDidDrag then suppresses the click that would otherwise
    /// fire on mouse-up (open/select), since a completed drag isn't a click.
    /// </summary>
    private async void OnTvCardPreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (e.LeftButton != System.Windows.Input.MouseButtonState.Pressed) return;
        if (_tvDragStartPoint is not { } start) return;
        if ((sender as FrameworkElement)?.Tag is not TvFile file || file.IsDirectory) return;

        var current = e.GetPosition(null);
        var delta = start - current;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        _tvDragStartPoint = null;
        _tvDidDrag = true;

        var localPath = await App.TvAdbClient.GetOrPullLocalFileAsync(file);
        if (localPath == null) return;

        _tvOutgoingDrag = true;
        try
        {
            var data = new System.Windows.DataObject(System.Windows.DataFormats.FileDrop, new[] { localPath });
            System.Windows.DragDrop.DoDragDrop((DependencyObject)sender, data, System.Windows.DragDropEffects.Copy);
        }
        finally
        {
            _tvOutgoingDrag = false;
        }
    }

    private void OnTvCheckboxClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        e.Handled = true;
        if ((sender as FrameworkElement)?.Tag is not TvFile file) return;
        ToggleTvSelection(file);
    }

    private void ToggleTvSelection(TvFile file)
    {
        file.IsSelected = !file.IsSelected;
        UpdateTvSelectionBar();
    }

    private void ClearTvSelection()
    {
        foreach (var file in TvFiles) file.IsSelected = false;
        UpdateTvSelectionBar();
    }

    private void UpdateTvSelectionBar()
    {
        var count = TvFiles.Count(f => f.IsSelected);
        TvSelectionBar.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        TvSelectionCountText.Text = count == 1 ? "1 selected" : $"{count} selected";
        IsTvSelecting = count > 0;
    }

    private void OnTvClearSelectionClick(object sender, RoutedEventArgs e) => ClearTvSelection();

    private async void OnTvBulkDownloadClick(object sender, RoutedEventArgs e)
    {
        var files = TvFiles.Where(f => f.IsSelected && !f.IsDirectory).ToList();
        ClearTvSelection();
        if (files.Count == 0) return;

        var dialog = new System.Windows.Forms.FolderBrowserDialog { Description = "Choose where to save the selected files" };
        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;

        var failures = 0;
        foreach (var file in files)
        {
            var localPath = Path.Combine(dialog.SelectedPath, file.Name);
            var result = await App.TvAdbClient.PullAsync(file.Path, localPath);
            if (!result.IsSuccess) failures++;
        }
        if (failures > 0) AppDialog.ShowInfo($"{failures} of {files.Count} file(s) couldn't be downloaded.", "TV Files");
    }

    private async void OnTvBulkDeleteClick(object sender, RoutedEventArgs e)
    {
        var files = TvFiles.Where(f => f.IsSelected).ToList();
        ClearTvSelection();
        if (files.Count == 0) return;

        var confirm = AppDialog.ShowConfirm(
            "This permanently deletes them from the TV. This can't be undone.",
            files.Count == 1 ? "Delete 1 item?" : $"Delete {files.Count} items?");
        if (!confirm) return;

        var failures = 0;
        foreach (var file in files)
        {
            var result = await App.TvAdbClient.DeleteAsync(file.Path);
            if (!result.IsSuccess) failures++;
        }
        await RefreshTvFilesAsync();
        if (failures > 0) AppDialog.ShowInfo($"{failures} of {files.Count} item(s) couldn't be deleted.", "TV Files");
    }

    private async void OnTvUpClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_tvCurrentPath == TvRootPath) return;
        var parent = _tvCurrentPath.TrimEnd('/');
        var lastSlash = parent.LastIndexOf('/');
        _tvCurrentPath = lastSlash <= 0 ? TvRootPath : parent[..lastSlash];
        if (_tvCurrentPath.Length < TvRootPath.Length) _tvCurrentPath = TvRootPath;
        ClearTvSelection();
        await RefreshTvFilesAsync();
    }

    private static readonly string TvOpenCacheDir = Path.Combine(Path.GetTempPath(), "PcCompanionTvOpen");

    private async Task OpenTvFileAsync(TvFile file)
    {
        Directory.CreateDirectory(TvOpenCacheDir);
        var localPath = Path.Combine(TvOpenCacheDir, file.Name);
        var result = await App.TvAdbClient.PullAsync(file.Path, localPath);
        if (!result.IsSuccess)
        {
            AppDialog.ShowInfo($"Couldn't open the file: {result.ErrorMessage}", "TV Files");
            return;
        }
        OpenFile(localPath);
    }

    private async void OnTvDownloadClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not TvFile file || file.IsDirectory) return;

        var dialog = new Microsoft.Win32.SaveFileDialog { FileName = file.Name };
        if (dialog.ShowDialog() != true) return;

        var result = await App.TvAdbClient.PullAsync(file.Path, dialog.FileName);
        if (!result.IsSuccess)
        {
            AppDialog.ShowInfo($"Download failed: {result.ErrorMessage}", "TV Files");
        }
    }

    /// <summary>
    /// Per-item Open/Save as/Rename/Delete menu, triggered by right-clicking
    /// anywhere on the card - not a ⋮ button. The button approach (both a
    /// WPF ContextMenu/Popup and a hand-rolled in-tree overlay) reliably
    /// failed on the very first click after a folder loads: confirmed via
    /// hit-test tracing that WPF's own hit-testing resolved that first click
    /// to the card's outer Border, not the button, even though the button
    /// was already visibly rendered there - a genuine WPF hit-test/timing
    /// quirk with a just-added small button, not a bug in this app's code,
    /// and nothing short of removing the button fixed it. Right-click uses
    /// WPF's own native context-menu input handling (a completely different,
    /// long-established code path from Button.Click), and targets the whole
    /// card rather than one small button, so there's no small hit-test
    /// target to land wrong on in the first place.
    /// </summary>
    private void OnTvCardRightClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not TvFile file) return;
        var card = (FrameworkElement)sender;

        var menuItemStyle = (Style)FindResource(typeof(System.Windows.Controls.MenuItem));
        var menu = new System.Windows.Controls.ContextMenu
        {
            Style = (Style)FindResource(typeof(System.Windows.Controls.ContextMenu)),
            PlacementTarget = card,
            Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint,
        };

        void AddOption(string label, Action onClick, bool isDestructive = false)
        {
            var item = new System.Windows.Controls.MenuItem { Header = label, Style = menuItemStyle };
            if (isDestructive)
            {
                item.Foreground = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#FF6B5E"));
            }
            item.Click += (_, _) => onClick();
            menu.Items.Add(item);
        }

        if (!file.IsDirectory)
        {
            AddOption("Open", () => _ = OpenTvFileAsync(file));
            AddOption("Save as…", () =>
            {
                var dialog = new Microsoft.Win32.SaveFileDialog { FileName = file.Name };
                if (dialog.ShowDialog() != true) return;
                _ = SaveTvFileAsAsync(file, dialog.FileName);
            });
        }
        AddOption("Rename", () => _ = RenameTvFileAsync(file));
        AddOption("Delete", () => _ = DeleteTvFileAsync(file), isDestructive: true);

        menu.IsOpen = true;
        e.Handled = true;
    }

    private async Task SaveTvFileAsAsync(TvFile file, string destinationPath)
    {
        var result = await App.TvAdbClient.PullAsync(file.Path, destinationPath);
        if (!result.IsSuccess) AppDialog.ShowInfo($"Download failed: {result.ErrorMessage}", "TV Files");
    }

    private async Task RenameTvFileAsync(TvFile file)
    {
        var dialog = new RenameDeviceWindow(file.Name);
        if (dialog.ShowDialog() != true) return;
        var result = await App.TvAdbClient.RenameAsync(file.Path, dialog.NewName);
        if (!result.IsSuccess)
        {
            AppDialog.ShowInfo($"Rename failed: {result.ErrorMessage}", "TV Files");
            return;
        }
        await RefreshTvFilesAsync();
    }

    private async Task DeleteTvFileAsync(TvFile file)
    {
        var confirm = AppDialog.ShowConfirm("This permanently deletes it from the TV. This can't be undone.", "Delete this item?");
        if (!confirm) return;
        var result = await App.TvAdbClient.DeleteAsync(file.Path);
        if (!result.IsSuccess)
        {
            AppDialog.ShowInfo($"Delete failed: {result.ErrorMessage}", "TV Files");
            return;
        }
        await RefreshTvFilesAsync();
    }

    private void OnTvUploadClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Multiselect = true };
        if (dialog.ShowDialog() != true) return;
        _ = ConfirmAndUploadTvFilesAsync(dialog.FileNames);
    }

    private void OnTvDragEnter(object sender, System.Windows.DragEventArgs e)
    {
        // A card being dragged OUT of this same window also tunnels through
        // this drop target (it's the ancestor of the card being dragged) -
        // without this guard, moving the dragged card a few pixels shows the
        // "drop to upload" overlay over its own source window.
        if (_tvOutgoingDrag) return;
        if (!e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)) return;
        TvDropOverlay.Visibility = Visibility.Visible;
    }

    private void OnTvDragLeave(object sender, System.Windows.DragEventArgs e)
    {
        TvDropOverlay.Visibility = Visibility.Collapsed;
    }

    private async void OnTvDrop(object sender, System.Windows.DragEventArgs e)
    {
        TvDropOverlay.Visibility = Visibility.Collapsed;
        if (_tvOutgoingDrag) return;
        if (!e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)) return;
        if (e.Data.GetData(System.Windows.DataFormats.FileDrop) is not string[] paths) return;
        await ConfirmAndUploadTvFilesAsync(paths);
    }

    private async Task ConfirmAndUploadTvFilesAsync(string[] localPaths)
    {
        var files = localPaths.Where(File.Exists).ToArray();
        if (files.Length == 0) return;

        var message = files.Length == 1
            ? $"Upload \"{Path.GetFileName(files[0])}\" to {_tvCurrentPath} on the TV?"
            : $"Upload {files.Length} files to {_tvCurrentPath} on the TV?";
        var confirm = AppDialog.ShowConfirm(message, "Upload to TV?");
        if (!confirm) return;

        var failures = 0;
        foreach (var localPath in files)
        {
            var result = await App.TvAdbClient.PushAsync(localPath, _tvCurrentPath);
            if (!result.IsSuccess) failures++;
        }
        await RefreshTvFilesAsync();
        if (failures > 0) AppDialog.ShowInfo($"{failures} of {files.Length} file(s) couldn't be uploaded.", "TV Files");
    }
}
