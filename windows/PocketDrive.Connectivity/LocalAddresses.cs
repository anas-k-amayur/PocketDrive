using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace PocketDrive.Connectivity;

public sealed record LocalAddress(IPAddress Address, int InterfaceIndex, string InterfaceName, bool IsWiFiDirect)
{
    public override string ToString() => $"{Address}  ·  {InterfaceName}";
}

public static class LocalAddresses
{
    public static IReadOnlyList<LocalAddress> GetAvailable()
    {
        var result = new List<LocalAddress> { new(IPAddress.Loopback, 0, "This PC only", false) };
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up ||
                adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel ||
                !adapter.Supports(NetworkInterfaceComponent.IPv4))
            {
                continue;
            }

            try
            {
                var properties = adapter.GetIPProperties();
                var ipv4 = properties.GetIPv4Properties();
                if (ipv4 is null)
                {
                    continue;
                }
                var isWiFiDirect = adapter.Description.Contains("Wi-Fi Direct", StringComparison.OrdinalIgnoreCase);
                result.AddRange(properties.UnicastAddresses
                    .Where(item => item.Address.AddressFamily == AddressFamily.InterNetwork
                        && IsLocalPeerAddress(item.Address))
                    .Select(item => new LocalAddress(item.Address, ipv4.Index, adapter.Name, isWiFiDirect)));
            }
            catch (NetworkInformationException)
            {
                // The adapter may have disconnected while its IPv4 configuration was queried.
            }
        }
        return result;
    }

    public static bool IsLocalPeerAddress(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }
        if (IPAddress.IsLoopback(address))
        {
            return address.Equals(IPAddress.Loopback);
        }

        var bytes = address.GetAddressBytes();
        return bytes[0] == 10 ||
            bytes[0] == 172 && bytes[1] is >= 16 and <= 31 ||
            bytes[0] == 192 && bytes[1] == 168 ||
            bytes[0] == 169 && bytes[1] == 254;
    }
}
