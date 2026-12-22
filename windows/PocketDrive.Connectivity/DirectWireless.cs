using System.Net;
using System.Security.Cryptography;
using Windows.Devices.Enumeration;
using Windows.Devices.WiFiDirect;
using Windows.Foundation;
using Windows.Security.Credentials;

namespace PocketDrive.Connectivity;

public enum WirelessMode { Off, WiFiDirect, PrivateAccessPoint }

public sealed record PrivateAccessPoint(string Ssid, string Passphrase);
public sealed record DirectPeer(string Name, IPAddress? LocalAddress, IPAddress? RemoteAddress);

public sealed class DirectWireless(SynchronizationContext ui, Func<string, bool> approvePeer) : IDisposable
{
    private WiFiDirectAdvertisementPublisher? _publisher;
    private WiFiDirectConnectionListener? _listener;
    private CancellationTokenSource? _session;
    private WiFiDirectDevice? _peerDevice;
    private bool _negotiating;

    public WirelessMode Mode { get; private set; }
    public PrivateAccessPoint? AccessPoint { get; private set; }
    public DirectPeer? Peer { get; private set; }
    public bool IsAdvertising { get; private set; }
    public string Status { get; private set; } = "Wi-Fi Direct is off.";

    // Public operations run on the supplied UI thread. WinRT events are marshaled to it.
    public event Action? StateChanged;

    public void Start(WirelessMode mode, Guid serverId)
    {
        if (mode is not (WirelessMode.WiFiDirect or WirelessMode.PrivateAccessPoint))
        {
            throw new ArgumentOutOfRangeException(nameof(mode));
        }
        Stop();
        try
        {
            Mode = mode;
            _session = new CancellationTokenSource();
            _publisher = new WiFiDirectAdvertisementPublisher();
            _publisher.StatusChanged += OnPublisherStatusChanged;
            var advertisement = _publisher.Advertisement;
            advertisement.IsAutonomousGroupOwnerEnabled = true;
            advertisement.ListenStateDiscoverability = WiFiDirectAdvertisementListenStateDiscoverability.Normal;
            advertisement.SupportedConfigurationMethods.Add(WiFiDirectConfigurationMethod.PushButton);

            if (mode == WirelessMode.PrivateAccessPoint)
            {
                var credentials = new PrivateAccessPoint($"PocketDrive-{serverId:N}"[..20],
                    Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12)));
                var legacy = advertisement.LegacySettings;
                legacy.Ssid = credentials.Ssid;
                legacy.Passphrase = new PasswordCredential { Password = credentials.Passphrase };
                legacy.IsEnabled = true;
                AccessPoint = credentials;
            }
            else
            {
                _listener = new WiFiDirectConnectionListener();
                _listener.ConnectionRequested += OnConnectionRequested;
            }

            Notify(mode == WirelessMode.WiFiDirect ? "Starting Wi-Fi Direct…" : "Starting private access point…");
            _publisher.Start();
        }
        catch
        {
            Stop();
            throw;
        }
    }

    public void Stop()
    {
        var listener = _listener;
        var publisher = _publisher;
        _listener = null;
        _publisher = null;
        Mode = WirelessMode.Off;
        AccessPoint = null;
        IsAdvertising = false;
        _negotiating = false;

        _session?.Cancel();
        _session?.Dispose();
        _session = null;
        if (listener is not null)
        {
            listener.ConnectionRequested -= OnConnectionRequested;
        }
        ReleasePeer();
        if (publisher is not null)
        {
            publisher.StatusChanged -= OnPublisherStatusChanged;
            if (publisher.Status is not (WiFiDirectAdvertisementPublisherStatus.Stopped
                or WiFiDirectAdvertisementPublisherStatus.Aborted))
            {
                publisher.Stop();
            }
        }
        Notify("Wi-Fi Direct is off.");
    }

    private void OnPublisherStatusChanged(WiFiDirectAdvertisementPublisher sender,
        WiFiDirectAdvertisementPublisherStatusChangedEventArgs args)
    {
        ui.Post(_ =>
        {
            if (sender != _publisher)
            {
                return;
            }
            IsAdvertising = args.Status == WiFiDirectAdvertisementPublisherStatus.Started;
            if (args.Status is WiFiDirectAdvertisementPublisherStatus.Aborted or WiFiDirectAdvertisementPublisherStatus.Stopped)
            {
                var status = args.Status == WiFiDirectAdvertisementPublisherStatus.Aborted
                    ? $"Wireless unavailable ({args.Error}). Check Wi-Fi, drivers and Windows Mobile Hotspot."
                    : "Windows stopped the wireless advertisement.";
                Stop();
                Notify(status);
                return;
            }
            Notify(args.Status switch
            {
                WiFiDirectAdvertisementPublisherStatus.Started when AccessPoint is not null => "Private access point is advertising.",
                WiFiDirectAdvertisementPublisherStatus.Started => "Wi-Fi Direct is discoverable. Choose this PC on Android.",
                _ => $"Wireless advertisement status is {args.Status}."
            });
        }, null);
    }

    private void OnConnectionRequested(WiFiDirectConnectionListener sender, WiFiDirectConnectionRequestedEventArgs args)
    {
        WiFiDirectConnectionRequest request;
        try
        {
            request = args.GetConnectionRequest();
        }
        catch (Exception error)
        {
            ui.Post(_ =>
            {
                if (sender == _listener)
                {
                    Notify($"Windows could not read the Wi-Fi Direct request (0x{error.HResult:X8}).");
                }
            }, null);
            return;
        }

        ui.Post(async _ =>
        {
            using (request)
            {
                if (sender != _listener || _session is null || _negotiating || _peerDevice is not null)
                {
                    return;
                }

                _negotiating = true;
                var cancellation = _session.Token;
                try
                {
                    await ConnectPeerAsync(request.DeviceInformation, cancellation);
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                }
                catch (Exception error)
                {
                    if (!cancellation.IsCancellationRequested)
                    {
                        Notify($"Windows could not establish Wi-Fi Direct (0x{error.HResult:X8}).");
                    }
                }
                finally
                {
                    if (sender == _listener)
                    {
                        _negotiating = false;
                    }
                }
            }
        }, null);
    }

    private async Task ConnectPeerAsync(DeviceInformation device, CancellationToken cancellation)
    {
        if (!device.Pairing.IsPaired)
        {
            if (!approvePeer(device.Name))
            {
                Notify("Wi-Fi Direct request declined.");
                return;
            }

            var pairing = device.Pairing.Custom;
            var parameters = new WiFiDirectConnectionParameters { GroupOwnerIntent = 15 };
            parameters.PreferenceOrderedConfigurationMethods.Add(WiFiDirectConfigurationMethod.PushButton);
            TypedEventHandler<DeviceInformationCustomPairing, DevicePairingRequestedEventArgs> onPairing =
                (_, args) =>
                {
                    if (!cancellation.IsCancellationRequested && args.PairingKind == DevicePairingKinds.ConfirmOnly)
                    {
                        args.Accept();
                    }
                };
            pairing.PairingRequested += onPairing;
            try
            {
                var result = await pairing.PairAsync(DevicePairingKinds.ConfirmOnly,
                    DevicePairingProtectionLevel.Default, parameters).AsTask(cancellation);
                if (result.Status is not (DevicePairingResultStatus.Paired or DevicePairingResultStatus.AlreadyPaired))
                {
                    Notify($"Windows pairing ended with status {result.Status}.");
                    return;
                }
            }
            finally
            {
                pairing.PairingRequested -= onPairing;
            }
        }

        cancellation.ThrowIfCancellationRequested();
        Notify("Establishing Wi-Fi Direct group…");
        // Windows requires FromIdAsync on the UI thread if it must present pairing UI.
        var connected = await WiFiDirectDevice.FromIdAsync(device.Id).AsTask(cancellation);
        if (connected is null)
        {
            Notify("Windows returned no Wi-Fi Direct connection.");
            return;
        }
        if (cancellation.IsCancellationRequested)
        {
            connected.Dispose();
            return;
        }

        _peerDevice = connected;
        connected.ConnectionStatusChanged += OnConnectionStatusChanged;
        UpdatePeer(connected, device.Name);
    }

    private void OnConnectionStatusChanged(WiFiDirectDevice sender, object args)
    {
        ui.Post(_ =>
        {
            if (sender == _peerDevice)
            {
                UpdatePeer(sender, Peer?.Name ?? "peer");
            }
        }, null);
    }

    private void UpdatePeer(WiFiDirectDevice device, string name)
    {
        if (device.ConnectionStatus == WiFiDirectConnectionStatus.Disconnected)
        {
            ReleasePeer();
            Notify("Wi-Fi Direct peer disconnected. Listening for reconnection.");
            return;
        }

        var endpoints = device.GetConnectionEndpointPairs()
            .Select(pair => new DirectPeer(name, ParseLocal(pair.LocalHostName.CanonicalName), ParseLocal(pair.RemoteHostName.CanonicalName)));
        Peer = endpoints.FirstOrDefault(pair => pair.LocalAddress is not null) ?? new DirectPeer(name, null, null);
        Notify(Peer.LocalAddress is null
            ? $"Wi-Fi Direct linked to {name}. Windows has not reported a local IPv4 endpoint."
            : $"Wi-Fi Direct linked to {name}. Peer {Peer.RemoteAddress?.ToString() ?? "address pending"}.");
    }

    private static IPAddress? ParseLocal(string host) =>
        IPAddress.TryParse(host, out var address) && LocalAddresses.IsLocalPeerAddress(address) ? address : null;

    private void ReleasePeer()
    {
        Peer = null;
        if (_peerDevice is { } connected)
        {
            _peerDevice = null;
            connected.ConnectionStatusChanged -= OnConnectionStatusChanged;
            connected.Dispose();
        }
    }

    private void Notify(string status)
    {
        Status = status;
        StateChanged?.Invoke();
    }

    public void Dispose() => Stop();
}
