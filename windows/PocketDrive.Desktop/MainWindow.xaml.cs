using System.ComponentModel;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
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
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly Forms.NotifyIcon _trayIcon;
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

    public MainWindow(DesktopOptions options)
    {
        InitializeComponent();
        _options = options;
        _trayIcon = CreateTrayIcon();
        Loaded += OnLoaded;
        StateChanged += OnWindowStateChanged;
        Closing += OnClosing;
        _timer.Tick += OnTick;
    }

    private async void OnLoaded(object sender, RoutedEventArgs args)
    {
        Loaded -= OnLoaded;
        NetworkChange.NetworkAddressChanged += OnAddressesChanged;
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
        try
        {
            _server = await PhaseZeroServer.StartAsync(_options.DataDirectory, _options.ListenAddress, _options.Port);
        }
        catch (Exception error)
        {
            ServerStatus.Text = $"Could not start the backup server. {error.Message}";
            StartButton.Visibility = Visibility.Visible;
            ClearQr("Backup server unavailable");
            return;
        }

        if (_closing)
            return;
        _server.ThumbnailProvider = DesktopThumbnails.Create;
        _server.BackupFinished += OnBackupFinished;
        ChooseFolderButton.IsEnabled = true;
        ServerStatus.Text = $"{_server.ServerName} · Server running on port {_server.Port}";
        RefreshAddresses();
        await (_dashboardRefresh = RefreshDashboardAsync(_server));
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
        _addresses = addresses;
        Addresses.ItemsSource = addresses;
        AddressStatus.Text = addresses.Length == 0
            ? "No usable local IPv4 address. Join a private Wi-Fi network or hotspot to pair a phone."
            : "Private IPv4 interfaces";
        PairButton.IsEnabled = addresses.Length > 0;
        if (addresses.Length == 0)
            ClearQr("Waiting for a local network");
        else if (changed)
            ShowNewQr();
    }

    private void NewQr_Click(object sender, RoutedEventArgs args) => ShowNewQr();

    private void ShowNewQr()
    {
        if (_server is not { } server || _addresses.Count == 0)
            return;
        var session = server.CreatePairingSession();
        var payload = JsonSerializer.Serialize(new
        {
            protocolVersion = PhaseZeroServer.ProtocolVersion,
            serverId = server.ServerId,
            serverName = server.ServerName,
            endpoints = _addresses.Take(MaxQrEndpoints).Select(address => address.Address.ToString()).ToArray(),
            port = server.Port,
            pairingToken = session.Token,
            expiresAt = session.ExpiresAt.ToUnixTimeSeconds(),
            certificateFingerprint = server.CertificateFingerprint
        });
        using var data = QRCodeGenerator.GenerateQrCode(payload, QRCodeGenerator.ECCLevel.M);
        using var image = new PngByteQRCode(data);
        using var stream = new MemoryStream(image.GetGraphic(pixelsPerModule: 6));
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        PairingQr.Source = bitmap;
        PairingPlaceholder.Visibility = Visibility.Collapsed;
        _qrExpiresAt = session.ExpiresAt;
        PairingStatus.Text = $"Single use · Expires at {session.ExpiresAt.LocalDateTime:t}";
    }

    private void ClearQr(string message)
    {
        _qrExpiresAt = null;
        PairingQr.Source = null;
        PairingStatus.Text = "";
        PairingPlaceholder.Text = message;
        PairingPlaceholder.Visibility = Visibility.Visible;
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
                ClearQr("QR code used. Generate a new code to pair another phone.");
        }
        if (_dashboardRefresh.IsCompleted && _destinationChange.IsCompleted)
            _dashboardRefresh = RefreshDashboardAsync(server);
    }

    private async Task RefreshDashboardAsync(PhaseZeroServer server)
    {
        try
        {
            var snapshot = await Task.Run(() => (Storage: server.GetStorage(), Activity: server.GetBackupActivity()));
            if (_closing || _server != server)
                return;

            var devices = server.GetTrustedDevices();
            var now = DateTimeOffset.Now;
            DeviceStatus.Visibility = devices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            Devices.ItemsSource = devices.Select(device => device.LastSeen is not { } lastSeen
                ? $"{device.Name} · Away"
                : now - lastSeen < TimeSpan.FromSeconds(90)
                    ? $"{device.Name} · Active"
                    : $"{device.Name} · Last active {lastSeen.LocalDateTime:g}").ToArray();
            RevokeButton.IsEnabled = devices.Count > 0;

            var storage = snapshot.Storage;
            _displayedDestination = storage.Id;
            DateFoldersCheckBox.IsChecked = server.GetBackupDateGrouping(storage.Id);
            DateFoldersCheckBox.IsEnabled = _destinationChange.IsCompleted;
            DestinationStatus.Text = storage.Available ? storage.Name : $"{storage.Name} · Unavailable";
            if (storage.Available && storage.CapacityBytes is > 0 && storage.FreeBytes is { } free)
            {
                var total = storage.CapacityBytes.Value;
                var used = Math.Clamp(total - free, 0, total);
                StorageUsage.Value = 100d * used / total;
                StorageUsage.Visibility = Visibility.Visible;
                StorageCapacity.Text = $"{FormatSize(total)} total · {FormatSize(used)} used · {FormatSize(free)} free";
            }
            else
            {
                StorageUsage.Visibility = Visibility.Collapsed;
                StorageCapacity.Text = "";
            }

            var activity = snapshot.Activity;
            ActivityStatus.Text = activity.ActiveTransfers switch
            {
                0 => "No active backups",
                1 => "1 active backup",
                _ => $"{activity.ActiveTransfers} active backups"
            };
            HistoryStatus.Visibility = activity.Recent.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            History.ItemsSource = activity.Recent.Take(6)
                .Select(item => $"{item.Name} · {FormatSize(item.Size)} · {DateTimeOffset.FromUnixTimeMilliseconds(item.VerifiedAt).LocalDateTime:g}")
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
                await (_dashboardRefresh = RefreshDashboardAsync(server));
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
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            DateFoldersCheckBox.IsChecked = server.GetBackupDateGrouping(destinationId);
            MessageBox.Show(this, error.Message, "Could not change backup folders", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Revoke_Click(object sender, RoutedEventArgs args)
    {
        if (_server is not { } server ||
            MessageBox.Show(this, "Remove backup access for every paired device?", "Revoke access",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        try
        {
            server.RevokeAllDevices();
            ClearQr("Generate a new QR code to pair a phone.");
            if (_dashboardRefresh.IsCompleted)
                _dashboardRefresh = RefreshDashboardAsync(server);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, error.Message, "Could not revoke access", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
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
                // Double a trailing backslash so it cannot escape the closing quote.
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

    private static string FormatSize(long bytes)
    {
        const long MiB = 1024L * 1024;
        const long GiB = 1024 * MiB;
        if (bytes >= GiB)
            return $"{(double)bytes / GiB:N1} GiB";
        if (bytes >= MiB)
            return $"{(double)bytes / MiB:N1} MiB";
        if (bytes >= 1024)
            return $"{bytes / 1024d:N1} KiB";
        return $"{bytes:N0} B";
    }

    private async void OnClosing(object? sender, CancelEventArgs args)
    {
        if (_shutdownComplete)
            return;
        args.Cancel = true;
        if (_closing)
            return;
        _closing = true;
        _timer.Stop();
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
                server.BackupFinished -= OnBackupFinished;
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
