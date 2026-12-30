using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using PocketDrive.Connectivity;
using PocketDrive.Server;
using QRCoder;
using Forms = System.Windows.Forms;

namespace PocketDrive.Desktop;

public partial class MainWindow : Window
{
    private const string StartupKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupName = "PocketDrive";
    private const int MaxQrEndpoints = 16;
    private readonly DesktopOptions _options;
    // Lightweight timer checks QR expiration and active transfers in RAM only (no periodic HDD spin-up).
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly Forms.NotifyIcon _trayIcon;
    private DeviceWatcher? _deviceWatcher;
    private IReadOnlyList<LocalAddress> _addresses = [];
    private PhaseZeroServer? _server;
    private Guid? _displayedDestination;
    private DateTimeOffset? _qrExpiresAt;
    private Task _startup = Task.CompletedTask;
    private Task _dashboardRefresh = Task.CompletedTask;
    private Task _destinationChange = Task.CompletedTask;
    private DateTimeOffset _notificationReadyAt;
    private int _completedSinceNotification;
    private bool _keepAwake;
    private bool _closing;
    private bool _shutdownComplete;
    private string _activeTab = "overview";

    public MainWindow(DesktopOptions options)
    {
        InitializeComponent();
        _options = options;
        _trayIcon = CreateTrayIcon();
        Loaded += OnLoaded;
        StateChanged += OnWindowStateChanged;
        Closing += OnClosing;
        _timer.Tick += OnTick;
        FoldersPage.Changed += OnChildDataChanged;
        MapPage.Locate += photo =>
        {
            SwitchTab("gallery");
            GalleryPage.Locate(photo);
        };
        MapPage.Fullscreen += ToggleFullscreen;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Escape && SidebarColumn.Width.Value == 0)
                ToggleFullscreen();
        };
        StoragePage.Changed += OnStorageChanged;
        DevicesPage.Changed += OnChildDataChanged;
        DevicesPage.RequestNewQr += (folderId, profileId) => ShowNewQr(folderId, profileId);
        DevicesPage.RequestRecovery += Reconnect;
    }

    private async void OnLoaded(object sender, RoutedEventArgs args)
    {
        Loaded -= OnLoaded;
        NetworkChange.NetworkAddressChanged += OnAddressesChanged;
        _deviceWatcher = new DeviceWatcher(this, OnHardwareDevicesChanged);
        ReadStartupSetting();
        if (_options.StartInTray)
            Hide();
        _timer.Start();
        await (_startup = StartServerAsync());
    }

    private async void Retry_Click(object sender, RoutedEventArgs args)
    {
        if (!_closing && _startup.IsCompleted)
            await (_startup = StartServerAsync());
    }

    private async Task StartServerAsync()
    {
        StartButton.Visibility = Visibility.Collapsed;
        ServerStatus.Text = "Starting the backup server…";
        NavServerState.Text = "Starting…";
        try
        {
            _server = await PhaseZeroServer.StartAsync(
                _options.DataDirectory, _options.ListenAddress, _options.Port, _options.LegacyPhase0Directory);
        }
        catch (Exception error)
        {
            ServerStatus.Text = $"Could not start the backup server. {error.Message}";
            NavServerState.Text = "Error";
            StartButton.Visibility = Visibility.Visible;
            ClearQr("Backup server unavailable");
            return;
        }

        if (_closing)
            return;
        _server.ThumbnailProvider = DesktopThumbnails.Create;
        _server.BackupFinished += OnBackupFinished;
        _server.LibraryChanged += OnLibraryChanged;
        ChooseFolderButton.IsEnabled = true;
        ServerStatus.Text = $"{_server.ServerName} · Server running on port {_server.Port}";
        NavServerState.Text = $"Port {_server.Port} · Running";

        GalleryPage.Attach(_server);
        MapPage.Attach(_server);
        FoldersPage.Attach(_server);
        StoragePage.Attach(_server);
        DevicesPage.Attach(_server);
        UpdateSettingsInfo(_server);

        RefreshAddresses();
        await (_dashboardRefresh = RefreshDashboardAsync(_server, refreshDiskHealth: false));
    }

    private void OnHardwareDevicesChanged()
    {
        MapPage.LibraryChanged();
        if (_closing || _server is not { } server)
            return;
        if (_dashboardRefresh.IsCompleted && _destinationChange.IsCompleted)
        {
            _dashboardRefresh = RefreshDashboardAsync(server, refreshDiskHealth: true);
            StoragePage.Refresh(refreshHealth: false);
            if (_activeTab == "gallery")
                GalleryPage.RefreshAll();
            FoldersPage.Refresh();
        }
    }

    private void OnChildDataChanged()
    {
        if (_closing || _server is not { } server)
            return;
        if (_qrExpiresAt.HasValue)
            ClearQr("Pairing settings changed. Choose a phone or generate a fresh code.");
        if (_activeTab == "gallery")
            GalleryPage.RefreshAll();
        if (_dashboardRefresh.IsCompleted)
            _dashboardRefresh = RefreshDashboardAsync(server, refreshDiskHealth: false);
    }

    private void OnStorageChanged()
    {
        if (_closing || _server is not { } server)
            return;
        FoldersPage.Refresh();
        if (_activeTab == "gallery")
            GalleryPage.RefreshAll();
        if (_dashboardRefresh.IsCompleted)
            _dashboardRefresh = RefreshDashboardAsync(server, refreshDiskHealth: false);
    }

    private void OnAddressesChanged(object? sender, EventArgs args) =>
        Dispatcher.InvokeAsync(() =>
        {
            if (!_closing && _server is not null)
                RefreshAddresses();
        });

    private void RefreshAddresses()
    {
        var addresses = LocalAddresses.GetAvailable()
            .Where(address => IPAddress.Any.Equals(_options.ListenAddress) || _options.ListenAddress.Equals(address.Address))
            .ToArray();
        var changed = !_addresses.SequenceEqual(addresses);
        if (changed) _addresses = addresses;
        Addresses.ItemsSource = addresses;
        AddressStatus.Text = addresses.Length == 0
            ? "No usable local IPv4 address. Join a private Wi-Fi network or hotspot to pair a phone."
            : "Private IPv4 interfaces";
        PairButton.IsEnabled = addresses.Length > 0;
        RecoverButton.IsEnabled = PairButton.IsEnabled;
        if (addresses.Length == 0)
            ClearQr("Waiting for a local network");
        else if (changed && _server is { } server)
        {
            ClearQr("Choose a phone to reconnect or pair with a new folder.");
            try
            {
                // Never silently replace a targeted code with one for a new
                // folder, including after a hotspot or interface change.
                if (server.GetTrustedDevices(includeRevoked: true).Count == 0 &&
                    server.ListFolders(includeArchived: true).Count == 0)
                    ShowNewQr();
            }
            catch (Exception) { ClearQr("Could not check existing pairings. Generate a code when ready."); }
        }
    }

    private void NewQr_Click(object sender, RoutedEventArgs args) => ShowNewQr();

    private void Recover_Click(object sender, RoutedEventArgs args) => Reconnect(null);

    private void Reconnect(TrustedDevice? previous)
    {
        if (_server is not { } server || _addresses.Count == 0 || _closing) return;
        var addresses = _addresses;
        ClearQr("Choose the previous pairing to reconnect a reinstalled phone.");
        try
        {
            var profiles = server.ListProfiles().Select(p => p.ProfileId).ToHashSet();
            var choices = PhoneRecovery.Candidates(server.GetTrustedDevices(),
                server.ListFolders().Where(f => profiles.Contains(f.ProfileId)));
            if (choices.Length == 0)
            {
                MessageBox.Show(this, "No active pairing is available. To add a separate pairing to an existing folder, use Devices & Pairing.",
                    "Reconnect reinstalled phone");
                return;
            }
            var selected = previous == null ? PhoneRecovery.Choose(this, choices) : choices.FirstOrDefault(c =>
                c.Device.DeviceId == previous.DeviceId && c.Folder.FolderId == previous.ActiveFolderId &&
                c.Folder.ProfileId == previous.ProfileId);
            if (selected == null)
            {
                if (previous != null) ClearQr("This pairing changed. Refresh Devices & Pairing and try again.");
                return;
            }
            if (!ReferenceEquals(addresses, _addresses) || _closing) return;
            if (MessageBox.Show(this, $"{selected.Description}\n\n" +
                "When the new installation activates this code, it replaces the previous phone’s access. " +
                "The scanning phone can back up, browse, restore and delete backups in this folder. " +
                "Existing photos and backups stay in place.\n\nGenerate a recovery code for this phone?",
                "Confirm replacement access", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
                != MessageBoxResult.Yes) return;
            if (ReferenceEquals(addresses, _addresses) && !_closing) ShowNewQr(recovery: selected);
        }
        catch (Exception) { ClearQr("Could not confirm the previous pairing. Try again."); }
    }

    private void ShowNewQr(Guid? targetFolderId = null, Guid? targetProfileId = null, PhoneRecovery? recovery = null)
    {
        if (_server is not { } server || _addresses.Count == 0 || _closing)
            return;
        ClearQr("Preparing a new code…");
        try
        {
            PairingSession session;
            string purpose;
            if (recovery != null)
            {
                purpose = $"Replace access for {recovery.Device.Name} · {recovery.Target}";
                session = server.CreateRecoverySession(recovery.Device.DeviceId, recovery.Folder.FolderId, recovery.Folder.ProfileId);
            }
            else if (targetFolderId is Guid folderId)
            {
                var folder = server.ListFolders().Single(f => f.FolderId == folderId);
                purpose = $"Separate pairing · Existing folder {folder.ProfileName} / {folder.DisplayName}";
                session = server.CreatePairingSession(targetFolderId: folderId, targetProfileId: folder.ProfileId);
            }
            else
            {
                var profiles = server.ListProfiles();
                var profile = targetProfileId is Guid id ? profiles.Single(p => p.ProfileId == id) : profiles.MinBy(p => p.CreatedAt)!;
                purpose = $"New device folder · {profile.DisplayName}";
                session = server.CreatePairingSession(targetProfileId: profile.ProfileId);
            }
            var endpoints = _addresses.Take(MaxQrEndpoints).Select(address => address.Address.ToString()).ToArray();
            var payload = PairingQrPayload.Encode(server, endpoints, session, recovery != null);
            using var data = QRCodeGenerator.GenerateQrCode(payload, QRCodeGenerator.ECCLevel.M);
            using var image = new PngByteQRCode(data);
            using var stream = new MemoryStream(image.GetGraphic(pixelsPerModule: 6));
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            _qrExpiresAt = session.ExpiresAt;
            var status = $"{purpose}\nSingle use · Expires at {session.ExpiresAt.LocalDateTime:t}";
            PairingQr.Source = bitmap;
            PairingPlaceholder.Visibility = Visibility.Collapsed;
            PairingStatus.Text = status;
            DevicesPage.UpdateQr(bitmap, status, "", true);
        }
        catch (Exception)
        {
            ClearQr("Could not create a QR code. Check the pairing and folder, then try again.");
        }
    }

    private void ClearQr(string message)
    {
        _server?.CancelPairingSession();
        _qrExpiresAt = null;
        PairingQr.Source = null;
        PairingStatus.Text = "";
        PairingPlaceholder.Text = message;
        PairingPlaceholder.Visibility = Visibility.Visible;
        DevicesPage.UpdateQr(null, "", message, _addresses.Count > 0 && _server is not null);
    }

    private void OnTick(object? sender, EventArgs args)
    {
        if (_closing || _server is not { } server)
            return;
        if (_qrExpiresAt is { } expiry)
        {
            if (DateTimeOffset.UtcNow >= expiry)
                ClearQr("QR code expired. Generate a new code to pair a phone.");
            else if (!server.HasActivePairingSession)
            {
                ClearQr("This code is no longer active. Check Devices & Pairing for connected phones.");
                DevicesPage.Refresh();
            }
        }
        if (_dashboardRefresh.IsCompleted && _destinationChange.IsCompleted)
            _dashboardRefresh = RefreshDashboardAsync(server, refreshDiskHealth: false);
    }

    private async Task RefreshDashboardAsync(PhaseZeroServer server, bool refreshDiskHealth)
    {
        try
        {
            var snapshot = await Task.Run(() =>
            {
                if (refreshDiskHealth)
                    server.RefreshStorageHealth();
                var storage = server.GetStorage();
                var activity = server.GetBackupActivity();
                var summary = server.QueryGallery(new GalleryQuery(Offset: 0, Limit: 1)).Summary;
                var devices = server.GetTrustedDevices();
                var locCount = server.ListLocations(refreshHealth: false).Count;
                var folderCount = server.ListFolders(includeArchived: false).Count;
                return (Storage: storage, Activity: activity, Summary: summary, Devices: devices, LocCount: locCount, FolderCount: folderCount);
            });
            if (_closing || _server != server)
                return;

            var now = DateTimeOffset.Now;
            DeviceStatus.Visibility = snapshot.Devices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            RecoveryPanel.Visibility = snapshot.Devices.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            Devices.ItemsSource = snapshot.Devices.Select(device =>
            {
                var status = device.LastSeen is not { } lastSeen
                    ? "Away"
                    : now - lastSeen < TimeSpan.FromSeconds(90)
                        ? "Active"
                        : $"Last active {lastSeen.LocalDateTime:g}";
                return $"{device.Name} · {device.ActiveFolderName} · {status}";
            }).ToArray();

            var storage = snapshot.Storage;
            if (storage.Id == Guid.Empty)
            {
                _displayedDestination = null;
                DateFoldersCheckBox.IsEnabled = false;
                DestinationStatus.Text = "No backup location selected yet. Choose an explicit folder on a local or removable disk.";
                StorageUsage.Visibility = Visibility.Collapsed;
                StorageCapacity.Text = "";
            }
            else
            {
                _displayedDestination = storage.Id;
                DateFoldersCheckBox.IsChecked = server.GetBackupDateGrouping(storage.Id);
                DateFoldersCheckBox.IsEnabled = _destinationChange.IsCompleted;
                var health = LocationHealthExtensions.Parse(storage.Health);
                DestinationStatus.Text = storage.Available
                    ? $"{storage.Name} · {storage.LastMountPath?.TrimEnd('\\') ?? "Mounted"}"
                    : $"{storage.Name} · {health.ToDisplayLabel()}";

                if (storage.CapacityBytes is > 0 && storage.FreeBytes is { } free)
                {
                    var total = storage.CapacityBytes.Value;
                    var used = Math.Clamp(total - free, 0, total);
                    StorageUsage.Value = 100d * used / total;
                    StorageUsage.Visibility = Visibility.Visible;
                    StorageCapacity.Text = storage.Available
                        ? $"{FormatHelpers.FormatSize(total)} total · {FormatHelpers.FormatSize(used)} used · {FormatHelpers.FormatSize(free)} free"
                        : $"Last seen: {FormatHelpers.FormatSize(total)} total · {FormatHelpers.FormatSize(free)} free (currently unavailable)";
                }
                else
                {
                    StorageUsage.Visibility = Visibility.Collapsed;
                    StorageCapacity.Text = "";
                }
            }

            var s = snapshot.Summary;
            LibrarySummaryText.Text =
                $"{s.TotalAssets:N0} items ({FormatHelpers.FormatSize(s.TotalBytes)}) across {snapshot.FolderCount} folder(s) and {snapshot.LocCount} location(s)\n" +
                $"{s.AvailableAssets:N0} available · {s.OfflineAssets:N0} offline · {s.MissingAssets:N0} missing";

            var activity = snapshot.Activity;
            ActivityStatus.Text = activity.ActiveTransfers switch
            {
                0 => "No active backups",
                1 => "1 active backup",
                _ => $"{activity.ActiveTransfers} active backups"
            };
            HistoryStatus.Visibility = activity.Recent.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            History.ItemsSource = activity.Recent.Take(6)
                .Select(item =>
                {
                    var parts = new[]
                    {
                        item.Name,
                        FormatHelpers.FormatSize(item.Size),
                        item.FolderName,
                        item.LocationName,
                        DateTimeOffset.FromUnixTimeMilliseconds(item.VerifiedAt).LocalDateTime.ToString("g")
                    }.Where(p => !string.IsNullOrWhiteSpace(p));
                    return string.Join(" · ", parts);
                })
                .ToArray();

            KeepComputerAwake(activity.ActiveTransfers > 0);
            if (_completedSinceNotification > 0 && activity.ActiveTransfers == 0 && now >= _notificationReadyAt)
                ShowCompletionNotification();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (!_closing)
            {
                DestinationStatus.Text = "Backup destination unavailable";
                StorageUsage.Visibility = Visibility.Collapsed;
                StorageCapacity.Text = "";
                KeepComputerAwake(false);
            }
        }
    }

    private void UpdateSettingsInfo(PhaseZeroServer server)
    {
        DataPathText.Text = $"Data directory: {server.DataDirectory}";
        var report = server.MigrationReport;
        if (report.Performed)
        {
            var phase0 = report.CopiedFromPhase0 ? " (copied non-destructively from Phase0)" : "";
            MigrationSummaryText.Text =
                $"Legacy data migrated{phase0}: {report.LocationsImported} location(s), {report.FoldersImported} folder(s), " +
                $"{report.DevicesImported} device(s), {report.AssetsImported} media record(s), {report.TransfersImported} transfer(s).";
        }
        else if (report.MigratedAt is not null)
        {
            var phase0 = report.CopiedFromPhase0 ? " (origin: Phase0 preserved intact)" : "";
            MigrationSummaryText.Text = $"Database migrated on {FormatHelpers.FormatTimestamp(report.MigratedAt)}{phase0}.";
        }
        else
        {
            MigrationSummaryText.Text = "Database initialized on SQLite (no legacy Phase0 migration needed).";
        }
        var cacheStats = server.GetThumbnailCacheStats();
        ThumbCacheText.Text = $"Cached thumbnails: {cacheStats.FileCount:N0} file(s) · {FormatHelpers.FormatSize(cacheStats.TotalBytes)}";
    }

    private void Nav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag)
            SwitchTab(tag);
    }

    private void OpenGallery_Click(object sender, RoutedEventArgs e) => SwitchTab("gallery");
    private void OpenStorage_Click(object sender, RoutedEventArgs e) => SwitchTab("storage");
    private void OpenDevices_Click(object sender, RoutedEventArgs e) => SwitchTab("devices");

    private WindowState beforeFullscreen;
    private void ToggleFullscreen()
    {
        if (SidebarColumn.Width.Value == 0)
        {
            WindowStyle = WindowStyle.SingleBorderWindow;
            WindowState = beforeFullscreen;
            SidebarColumn.Width = new GridLength(196);
        }
        else
        {
            beforeFullscreen = WindowState;
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
            SidebarColumn.Width = new GridLength(0);
        }
    }

    private void Maps_Click(object sender, RoutedEventArgs e)
    {
        SwitchTab("map");
        MapPage.ManageMaps();
    }

    private void Privacy_Click(object sender, RoutedEventArgs e)
    {
        SwitchTab("map");
        MapPage.OpenPrivacy();
    }

    private void SwitchTab(string tag)
    {
        if (_activeTab == "map" && tag != "map" && SidebarColumn.Width.Value == 0) ToggleFullscreen();
        _activeTab = tag;
        OverviewPage.Visibility = tag == "overview" ? Visibility.Visible : Visibility.Collapsed;
        GalleryPage.Visibility = tag == "gallery" ? Visibility.Visible : Visibility.Collapsed;
        MapPage.Visibility = tag == "map" ? Visibility.Visible : Visibility.Collapsed;
        FoldersPage.Visibility = tag == "folders" ? Visibility.Visible : Visibility.Collapsed;
        StoragePage.Visibility = tag == "storage" ? Visibility.Visible : Visibility.Collapsed;
        DevicesPage.Visibility = tag == "devices" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = tag == "settings" ? Visibility.Visible : Visibility.Collapsed;

        var active = (Style)FindResource("NavButtonActive");
        var normal = (Style)FindResource("NavButton");
        NavOverview.Style = tag == "overview" ? active : normal;
        NavGallery.Style = tag == "gallery" ? active : normal;
        NavMap.Style = tag == "map" ? active : normal;
        NavFolders.Style = tag == "folders" ? active : normal;
        NavStorage.Style = tag == "storage" ? active : normal;
        NavDevices.Style = tag == "devices" ? active : normal;
        NavSettings.Style = tag == "settings" ? active : normal;

        if (_server is null) return;
        switch (tag)
        {
            case "gallery": GalleryPage.RefreshAll(); break;
            case "folders": FoldersPage.Refresh(); break;
            case "storage": StoragePage.Refresh(refreshHealth: false); break;
            case "devices": DevicesPage.Refresh(); break;
            case "settings": UpdateSettingsInfo(_server); break;
        }
    }

    private async void ChooseFolder_Click(object sender, RoutedEventArgs args)
    {
        if (_closing || _server is not { } server)
            return;
        var dialog = new OpenFolderDialog { Title = "Choose a PocketDrive backup destination" };
        if (dialog.ShowDialog(this) != true)
            return;
        ChooseFolderButton.IsEnabled = false;
        DateFoldersCheckBox.IsEnabled = false;
        try
        {
            await (_destinationChange = Task.Run(() => server.ConfigureStorage(dialog.FolderName)));
            await _dashboardRefresh;
            if (!_closing)
            {
                await (_dashboardRefresh = RefreshDashboardAsync(server, refreshDiskHealth: false));
                StoragePage.Refresh(refreshHealth: false);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (!_closing)
                MessageBox.Show(this, error.Message, "Could not set backup destination", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            ChooseFolderButton.IsEnabled = !_closing;
            DateFoldersCheckBox.IsEnabled = !_closing && _displayedDestination is not null;
        }
    }

    private void DateFolders_Click(object sender, RoutedEventArgs args)
    {
        if (_server is not { } server || _displayedDestination is not { } destinationId)
            return;
        try
        {
            server.SetBackupDateGrouping(destinationId, DateFoldersCheckBox.IsChecked == true);
            StoragePage.Refresh(refreshHealth: false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            DateFoldersCheckBox.IsChecked = server.GetBackupDateGrouping(destinationId);
            MessageBox.Show(this, error.Message, "Could not change backup folders", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OpenDataFolder_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start("explorer.exe", $"\"{_options.DataDirectory}\""); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "PocketDrive", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void ClearThumbCache_Click(object sender, RoutedEventArgs e)
    {
        if (_server is not { } server) return;
        if (MessageBox.Show(this, "Clear cached thumbnails? Backup metadata and original media files are unaffected.",
                "Clear thumbnail cache", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        server.ClearThumbnailCache();
        UpdateSettingsInfo(server);
    }

    private Forms.NotifyIcon CreateTrayIcon()
    {
        var icon = Environment.ProcessPath is { } executable
            ? System.Drawing.Icon.ExtractAssociatedIcon(executable)
            : null;
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open PocketDrive", null, (_, _) => Dispatcher.InvokeAsync(RestoreWindow));
        menu.Items.Add("Exit PocketDrive", null, (_, _) => Dispatcher.InvokeAsync(Close));
        var tray = new Forms.NotifyIcon
        {
            Icon = icon ?? (System.Drawing.Icon)System.Drawing.SystemIcons.Application.Clone(),
            ContextMenuStrip = menu,
            Text = "PocketDrive",
            Visible = true
        };
        tray.DoubleClick += (_, _) => Dispatcher.InvokeAsync(RestoreWindow);
        tray.BalloonTipClicked += (_, _) => Dispatcher.InvokeAsync(RestoreWindow);
        return tray;
    }

    private void OnBackupFinished(BackupHistoryItem _) =>
        Dispatcher.InvokeAsync(() =>
        {
            if (!_closing)
            {
                _completedSinceNotification++;
                _notificationReadyAt = DateTimeOffset.Now.AddSeconds(3);
                if (_activeTab == "gallery")
                    GalleryPage.RefreshAll();
            }
        });

    private void OnLibraryChanged() =>
        Dispatcher.InvokeAsync(() =>
        {
            MapPage.LibraryChanged();
            if (!_closing && _server is { } server)
            {
                if (_activeTab == "gallery")
                    GalleryPage.RefreshAll();
                FoldersPage.Refresh();
                StoragePage.Refresh(refreshHealth: false);
                if (_dashboardRefresh.IsCompleted)
                    _dashboardRefresh = RefreshDashboardAsync(server, refreshDiskHealth: false);
            }
        });

    private void ShowCompletionNotification()
    {
        var summary = _completedSinceNotification == 1
            ? "1 item was verified and saved."
            : $"{_completedSinceNotification} items were verified and saved.";
        _completedSinceNotification = 0;
        _trayIcon.ShowBalloonTip(5000, "PocketDrive backup complete", summary, Forms.ToolTipIcon.Info);
    }

    private void Minimize_Click(object sender, RoutedEventArgs args) => WindowState = WindowState.Minimized;

    private void OnWindowStateChanged(object? sender, EventArgs args)
    {
        if (WindowState == WindowState.Minimized)
            Hide();
    }

    private void RestoreWindow()
    {
        if (_closing)
            return;
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void ReadStartupSetting()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StartupKey);
            StartupCheckBox.IsChecked = key?.GetValue(StartupName) is string;
            StartupCheckBox.IsEnabled = true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            StartupCheckBox.IsEnabled = false;
            StartupCheckBox.ToolTip = "Windows startup settings are unavailable for this account.";
        }
    }

    private void Startup_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(StartupKey);
            if (StartupCheckBox.IsChecked == true)
            {
                var executable = Environment.ProcessPath ?? throw new IOException("The executable path is unavailable.");
                var path = _options.DataDirectory;
                var escape = new string('\\', path.Length - path.TrimEnd('\\').Length);
                key.SetValue(StartupName, $"\"{executable}\" --tray --data \"{path}{escape}\" --listen {_options.ListenAddress} --port {_options.Port}");
            }
            else
            {
                key.DeleteValue(StartupName, throwOnMissingValue: false);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            MessageBox.Show(this, error.Message, "Could not change Windows startup", MessageBoxButton.OK, MessageBoxImage.Warning);
            ReadStartupSetting();
        }
    }

    private void KeepComputerAwake(bool required)
    {
        if (required == _keepAwake)
            return;
        const uint continuous = 0x80000000;
        const uint systemRequired = 0x00000001;
        if (SetThreadExecutionState(required ? continuous | systemRequired : continuous) != 0)
            _keepAwake = required;
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint executionState);

    private async void OnClosing(object? sender, CancelEventArgs args)
    {
        if (_shutdownComplete)
            return;
        args.Cancel = true;
        if (_closing)
            return;
        _closing = true;
        _timer.Stop();
        GalleryPage.CancelPending();
        MapPage.Detach();
        _deviceWatcher?.Dispose();
        NetworkChange.NetworkAddressChanged -= OnAddressesChanged;
        KeepComputerAwake(false);
        _trayIcon.Visible = false;
        try
        {
            await _startup;
            await _dashboardRefresh;
            try { await _destinationChange; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
            if (_server is { } server)
            {
                StoragePage.Detach();
                server.BackupFinished -= OnBackupFinished;
                server.LibraryChanged -= OnLibraryChanged;
                await server.DisposeAsync();
            }
        }
        finally
        {
            var icon = _trayIcon.Icon;
            var menu = _trayIcon.ContextMenuStrip;
            _trayIcon.Dispose();
            menu?.Dispose();
            icon?.Dispose();
            _shutdownComplete = true;
            _ = Dispatcher.BeginInvoke(Close);
        }
    }
}
