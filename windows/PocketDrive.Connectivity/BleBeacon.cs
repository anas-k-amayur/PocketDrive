using System.Text;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Storage.Streams;

namespace PocketDrive.Connectivity;

public sealed class BleBeacon : IDisposable
{
    // Experimental company identifier used in Microsoft's BLE advertisement sample.
    private const ushort ExperimentalCompanyId = 0xfffe;
    private BluetoothLEAdvertisementPublisher? _publisher;
    private string? _id;

    public event Action<string>? StatusChanged;
    public bool IsActive => _publisher?.Status is BluetoothLEAdvertisementPublisherStatus.Started
        or BluetoothLEAdvertisementPublisherStatus.Waiting;

    public void Start(Guid serverId)
    {
        Stop();
        using var writer = new DataWriter();
        writer.WriteBytes(Encoding.ASCII.GetBytes("PocketDrive"));
        writer.WriteByte(1);
        var id = serverId.ToString("N")[..8];
        writer.WriteBytes(Encoding.ASCII.GetBytes(id));

        var advertisement = new BluetoothLEAdvertisement();
        advertisement.ManufacturerData.Add(new BluetoothLEManufacturerData(ExperimentalCompanyId, writer.DetachBuffer()));
        var publisher = new BluetoothLEAdvertisementPublisher(advertisement);
        _publisher = publisher;
        _id = id;
        publisher.StatusChanged += OnStatusChanged;
        try
        {
            publisher.Start();
        }
        catch
        {
            Stop();
            throw;
        }
    }

    public void Stop()
    {
        if (_publisher is not { } publisher)
        {
            return;
        }

        _publisher = null;
        _id = null;
        publisher.StatusChanged -= OnStatusChanged;
        if (publisher.Status is BluetoothLEAdvertisementPublisherStatus.Started
            or BluetoothLEAdvertisementPublisherStatus.Waiting)
        {
            publisher.Stop();
        }
        StatusChanged?.Invoke("Bluetooth beacon stopped.");
    }

    private void OnStatusChanged(BluetoothLEAdvertisementPublisher sender,
        BluetoothLEAdvertisementPublisherStatusChangedEventArgs args)
    {
        if (sender == _publisher)
        {
            StatusChanged?.Invoke(args.Status switch
            {
                BluetoothLEAdvertisementPublisherStatus.Started => $"Bluetooth beacon broadcasting · {_id}",
                BluetoothLEAdvertisementPublisherStatus.Waiting => "Waiting for a Bluetooth advertising slot.",
                BluetoothLEAdvertisementPublisherStatus.Aborted => $"Bluetooth beacon unavailable ({args.Error}).",
                _ => $"Bluetooth beacon {args.Status.ToString().ToLowerInvariant()}."
            });
        }
    }

    public void Dispose() => Stop();
}
