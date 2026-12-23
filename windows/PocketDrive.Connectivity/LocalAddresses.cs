using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace PocketDrive.Connectivity;

public sealed record LocalAddress(IPAddress Address, int InterfaceIndex, string InterfaceName)
{
    public override string ToString() => $"{Address}  ·  {InterfaceName}";
}

public static class LocalAddresses
{
    public static IReadOnlyList<LocalAddress> GetAvailable()
    {
        var result = new List<LocalAddress>();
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
                result.AddRange(properties.UnicastAddresses
                    .Where(item => item.Address.AddressFamily == AddressFamily.InterNetwork
                        && item.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Preferred
                        && IsLocalPeerAddress(item.Address))
                    .Select(item => new LocalAddress(item.Address, ipv4.Index, adapter.Name)));
            }
            catch (NetworkInformationException)
            {
                // The adapter may have disconnected while its IPv4 configuration was queried.
            }
        }
        return result.OrderBy(item => item.Address.GetAddressBytes()[0] == 169)
            .ThenBy(item => item.Address.ToString(), StringComparer.Ordinal)
            .ThenBy(item => item.InterfaceIndex)
            .DistinctBy(item => item.Address)
            .ToArray();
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
