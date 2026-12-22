using System.ComponentModel;
using System.Net;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Threading;
using PocketDrive.Connectivity;
using PocketDrive.Server;

namespace PocketDrive.Desktop;

public partial class MainWindow : Window
{
    private readonly DesktopOptions _options;
    private readonly DirectWireless _wireless;
    private readonly BleBeacon _beacon = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly SemaphoreSlim _serverTransition = new(1);
    private IReadOnlyList<LocalAddress> _addresses = [];
    private HashSet<IPAddress> _addressesBeforeWireless = [];
    private PhaseZeroServer? _server;
    private DnsSdAdvertisement? _advertisement;
    private DateTimeOffset? _codeExpiresAt;
    private IPAddress? _failedAutomaticAddress;
    private IPAddress _manualAddress;
    private int _port;
    private bool _followWireless;
    private bool _serverDesired;
    private bool _usingWirelessAddress;
    private bool _busy;
    private bool _closing;
    private bool _shutdownComplete;

    public MainWindow(DesktopOptions options)
    {
        InitializeComponent();
        _options = options;
        _manualAddress = options.ListenAddress;
        _port = options.Port;
        PortBox.Text = _port.ToString();
        _wireless = new DirectWireless(new DispatcherSynchronizationContext(Dispatcher), ApprovePeer);
        _wireless.StateChanged += UpdateWireless;
        _beacon.StatusChanged += message => Dispatcher.InvokeAsync(() =>
        {
            BleStatus.Text = message;
            UpdateButtons();
        });

        Loaded += OnLoaded;
        Closing += OnClosing;
        _timer.Tick += OnTick;
        UpdateWireless();
        UpdateButtons();
    }

    private async void OnLoaded(object sender, RoutedEventArgs args)
    {
        Loaded -= OnLoaded;
        NetworkChange.NetworkAddressChanged += OnAddressesChanged;
        RefreshAddresses();
        _timer.Start();
        _serverDesired = true;
        var address = _addresses.FirstOrDefault(item => item.Address.Equals(_manualAddress));
        if (address is null)
        {
            ServerStatus.Text = $"The configured address {_manualAddress} is unavailable. Select a local address.";
            _serverDesired = false;
            return;
        }
        await ConfigureServerAsync(address, _port, automatic: false);
    }

    private async void ApplyServer_Click(object sender, RoutedEventArgs args)
    {
        if (!DesktopOptions.TryGetPort(PortBox.Text, out var port))
        {
            ServerStatus.Text = "Enter a port between 1 and 65535.";
            return;
        }
        if (AddressBox.SelectedItem is not LocalAddress address)
        {
            ServerStatus.Text = "Choose an available IPv4 listen address.";
            return;
        }

        _port = port;
        _manualAddress = address.Address;
        _followWireless = false;
        _failedAutomaticAddress = null;
        _serverDesired = true;
        await ConfigureServerAsync(address, _port, automatic: false);
    }

    private async void StopServer_Click(object sender, RoutedEventArgs args)
    {
        _serverDesired = false;
        await RunServerOperationAsync(async () =>
        {
            try
            {
                _beacon.Stop();
            }
            finally
            {
                await StopServerAsync();
            }
        });
    }

    private Task ConfigureServerAsync(LocalAddress address, int port, bool automatic) =>
        RunServerOperationAsync(async () =>
        {
            if (_server is { } running && running.ListenAddress.Equals(address.Address) && running.Port == port)
            {
                _usingWirelessAddress = automatic;
                return;
            }

            await StopServerAsync();
            ServerStatus.Text = $"Starting on {address.Address}:{port}…";
            try
            {
                _server = await PhaseZeroServer.StartAsync(_options.DataDirectory, address.Address, port);
            }
            catch
            {
                if (automatic)
                {
                    _failedAutomaticAddress = address.Address;
                }
                throw;
            }

            _usingWirelessAddress = automatic;
            AddressBox.SelectedItem = address;
            ServerStatus.Text = $"Listening at https://{_server.ListenAddress}:{_server.Port}";
            FingerprintBox.Text = _server.CertificateFingerprint;
            if (IPAddress.IsLoopback(address.Address))
            {
                DiscoveryStatus.Text = "Local to this PC. Start wireless or select a LAN address to connect Android.";
                return;
            }

            try
            {
                var id = Guid.Parse(_server.ServerId);
                _advertisement = await DnsSdAdvertisement.RegisterAsync(address, port, id);
                DiscoveryStatus.Text = $"Advertising PocketDrive-{id.ToString("N")[..8]} on the selected interface.";
            }
            catch (Exception error)
            {
                DiscoveryStatus.Text = $"Local discovery unavailable. Use the address above ({error.Message}).";
            }
        });

    private async Task StopServerAsync()
    {
        var advertisement = _advertisement;
        var server = _server;
        _advertisement = null;
        _server = null;
        _usingWirelessAddress = false;
        ClearPairingCode();
        FingerprintBox.Clear();
        if (advertisement is not null)
        {
            try
            {
                await advertisement.DisposeAsync();
            }
            catch (Win32Exception)
            {
                // The native registration is also removed when the process exits.
            }
        }
        if (server is not null)
        {
            await server.DisposeAsync();
        }
        ServerStatus.Text = "Server stopped.";
        DiscoveryStatus.Text = "Local discovery stopped.";
    }

    private async Task RunServerOperationAsync(Func<Task> operation)
    {
        await _serverTransition.WaitAsync();
        try
        {
            if (_closing)
            {
                return;
            }
            _busy = true;
            UpdateButtons();
            await operation();
        }
        catch (Exception error)
        {
            ServerStatus.Text = $"Server error. {error.Message}";
        }
        finally
        {
            _busy = false;
            UpdateButtons();
            _serverTransition.Release();
        }
    }

    private void StartDirect_Click(object sender, RoutedEventArgs args) => StartWireless(WirelessMode.WiFiDirect);

    private void StartAccessPoint_Click(object sender, RoutedEventArgs args) => StartWireless(WirelessMode.PrivateAccessPoint);

    private void StartWireless(WirelessMode mode)
    {
        if (_server is not { } server)
        {
            return;
        }
        _followWireless = true;
        _failedAutomaticAddress = null;
        _addressesBeforeWireless = _addresses.Select(item => item.Address).ToHashSet();
        try
        {
            _wireless.Start(mode, Guid.Parse(server.ServerId));
        }
        catch (Exception error)
        {
            DisplayWirelessError(error);
        }
    }

    private void StopWireless_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            _wireless.Stop();
        }
        catch (Exception error)
        {
            DisplayWirelessError(error);
        }
    }

    private void DisplayWirelessError(Exception error)
    {
        UpdateWireless();
        WirelessStatus.Text = $"Wireless unavailable (0x{error.HResult:X8}). Check Wi-Fi, drivers and Windows Mobile Hotspot.";
    }

    private void ToggleBle_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            if (_beacon.IsActive)
            {
                _beacon.Stop();
            }
            else if (_server is { } server)
            {
                _beacon.Start(Guid.Parse(server.ServerId));
            }
        }
        catch (Exception error)
        {
            BleStatus.Text = $"Bluetooth advertising unavailable (0x{error.HResult:X8}).";
        }
        UpdateButtons();
    }

    private void NewCode_Click(object sender, RoutedEventArgs args)
    {
        if (_server is not { } server)
        {
            return;
        }
        CodeBox.Text = server.CreatePairingCode();
        _codeExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5);
        UpdateCodeClock();
    }

    private void Revoke_Click(object sender, RoutedEventArgs args)
    {
        if (_server is not { } server ||
            MessageBox.Show(this, "Remove storage access for every paired Android device?", "Revoke access",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            server.RevokeAllDevices();
            ClearPairingCode();
            UpdateDeviceCount();
        }
        catch (Exception error)
        {
            DeviceStatus.Text = $"Could not revoke access. {error.Message}";
        }
    }

    private bool ApprovePeer(string name) =>
        MessageBox.Show(this, $"Allow {name} to join the Wi-Fi Direct group?", "Wi-Fi Direct connection",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    private void OnAddressesChanged(object? sender, EventArgs args) =>
        Dispatcher.InvokeAsync(() =>
        {
            if (!_closing)
            {
                RefreshAddresses();
            }
        });

    private void RefreshAddresses()
    {
        var addresses = LocalAddresses.GetAvailable();
        if (_addresses.SequenceEqual(addresses))
        {
            return;
        }
        var selected = (AddressBox.SelectedItem as LocalAddress)?.Address ?? _manualAddress;
        _addresses = addresses;
        AddressBox.ItemsSource = addresses;
        AddressBox.SelectedItem = addresses.FirstOrDefault(item => item.Address.Equals(selected))
            ?? addresses.First(item => IPAddress.IsLoopback(item.Address));
    }

    private async void OnTick(object? sender, EventArgs args)
    {
        UpdateCodeClock();
        UpdateDeviceCount();
        if (_serverDesired && _followWireless && !_busy)
        {
            var candidate = GetWirelessAddress();
            if (candidate is not null && !candidate.Address.Equals(_failedAutomaticAddress))
            {
                if (!_usingWirelessAddress || !_server!.ListenAddress.Equals(candidate.Address))
                {
                    await ConfigureServerAsync(candidate, _port, automatic: true);
                }
            }
            else if (candidate is null && _usingWirelessAddress)
            {
                var fallback = _addresses.FirstOrDefault(item => item.Address.Equals(_manualAddress))
                    ?? _addresses.First(item => IPAddress.IsLoopback(item.Address));
                await ConfigureServerAsync(fallback, _port, automatic: false);
            }
        }
    }

    private LocalAddress? GetWirelessAddress()
    {
        if (!_wireless.IsAdvertising)
        {
            return null;
        }

        if (_wireless.Peer?.LocalAddress is { } direct)
        {
            return _addresses.FirstOrDefault(item => item.Address.Equals(direct));
        }
        var candidates = _addresses
            .Where(item => item.IsWiFiDirect && !_addressesBeforeWireless.Contains(item.Address))
            .Take(2).ToArray();
        return candidates.Length == 1 ? candidates[0] : null;
    }

    private void UpdateWireless()
    {
        WirelessStatus.Text = _wireless.Status;
        var accessPoint = _wireless.AccessPoint;
        AccessPointDetails.Visibility = accessPoint is null ? Visibility.Collapsed : Visibility.Visible;
        SsidBox.Text = accessPoint?.Ssid ?? "";
        PassphraseBox.Text = accessPoint?.Passphrase ?? "";
        RefreshAddresses();
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var running = _server is not null;
        ApplyServerButton.Content = running ? "Apply server address" : "Start server";
        ApplyServerButton.IsEnabled = !_busy;
        StopServerButton.IsEnabled = running && !_busy;
        PairButton.IsEnabled = running && !_busy;
        RevokeButton.IsEnabled = running && !_busy;
        DirectButton.IsEnabled = running && !_busy && _wireless.Mode != WirelessMode.WiFiDirect;
        AccessPointButton.IsEnabled = running && !_busy && _wireless.Mode != WirelessMode.PrivateAccessPoint;
        StopWirelessButton.IsEnabled = _wireless.Mode != WirelessMode.Off;
        BleButton.IsEnabled = running || _beacon.IsActive;
        BleButton.Content = _beacon.IsActive ? "Stop BLE beacon" : "Start BLE beacon";
    }

    private void UpdateDeviceCount()
    {
        DeviceStatus.Text = _server is { } server ? $"Trusted devices · {server.DeviceCount}" : "";
    }

    private void UpdateCodeClock()
    {
        if (_codeExpiresAt is not { } expiry)
        {
            return;
        }
        var remaining = expiry - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            ClearPairingCode();
            CodeExpiry.Text = "Code expired";
            return;
        }
        CodeExpiry.Text = $"Expires in {remaining:m\\:ss}";
    }

    private void ClearPairingCode()
    {
        _codeExpiresAt = null;
        CodeBox.Clear();
        CodeExpiry.Text = "";
    }

    private async void OnClosing(object? sender, CancelEventArgs args)
    {
        if (_shutdownComplete)
        {
            return;
        }
        args.Cancel = true;
        if (_closing)
        {
            return;
        }
        _closing = true;
        _timer.Stop();
        NetworkChange.NetworkAddressChanged -= OnAddressesChanged;
        await _serverTransition.WaitAsync();
        try
        {
            _wireless.Dispose();
            _beacon.Dispose();
        }
        finally
        {
            try
            {
                await StopServerAsync();
            }
            finally
            {
                _serverTransition.Release();
                _shutdownComplete = true;
                // Also works when the async work completed inside this Closing callback.
                _ = Dispatcher.BeginInvoke(Close);
            }
        }
    }
}
