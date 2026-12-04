using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Clip2PC.Services;

public sealed record NetworkEndpointInfo(
    string InterfaceName,
    string Description,
    IPAddress Address,
    IPAddress BroadcastAddress,
    int Priority);

public static class NetworkHelper
{
    private static readonly string[] VirtualKeywords =
    [
        "vethernet", "wsl", "hyper-v", "virtualbox", "vmware", "docker", "loopback", "tailscale", "zerotier"
    ];

    public static IReadOnlyList<NetworkEndpointInfo> GetActiveIPv4Endpoints()
    {
        var results = new List<NetworkEndpointInfo>();

        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;

                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                    continue;

                string descLower = $"{nic.Name} {nic.Description}".ToLowerInvariant();
                bool isVirtual = VirtualKeywords.Any(k => descLower.Contains(k, StringComparison.Ordinal));

                IPInterfaceProperties ipProps = nic.GetIPProperties();
                bool hasGateway = ipProps.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !IPAddress.IsLoopback(g.Address));

                foreach (UnicastIPAddressInformation uni in ipProps.UnicastAddresses)
                {
                    if (uni.Address.AddressFamily != AddressFamily.InterNetwork)
                        continue;

                    byte[] bytes = uni.Address.GetAddressBytes();
                    // Skip APIPA (169.254.x.x) and loopback (127.x.x.x)
                    if (bytes[0] == 127 || (bytes[0] == 169 && bytes[1] == 254))
                        continue;

                    IPAddress broadcast = ComputeDirectedBroadcast(uni.Address, uni.IPv4Mask);

                    int priority = ComputePriority(nic, descLower, isVirtual, hasGateway, bytes);
                    results.Add(new NetworkEndpointInfo(
                        nic.Name,
                        nic.Description,
                        uni.Address,
                        broadcast,
                        priority));
                }
            }
        }
        catch
        {
            // Fall back cleanly if interface enumeration hits a transient driver error
        }

        return results
            .OrderByDescending(e => e.Priority)
            .ThenBy(e => e.Address.ToString(), StringComparer.Ordinal)
            .ToList();
    }

    public static string GetPrimaryLocalIp()
    {
        var endpoints = GetActiveIPv4Endpoints();
        return endpoints.Count > 0 ? endpoints[0].Address.ToString() : "127.0.0.1";
    }

    private static int ComputePriority(
        NetworkInterface nic,
        string descLower,
        bool isVirtual,
        bool hasGateway,
        byte[] ipBytes)
    {
        int score = 0;

        if (!isVirtual) score += 100;
        if (hasGateway) score += 50;

        // Private LAN ranges (192.168.x.x, 10.x.x.x, 172.16-31.x.x)
        bool isPrivate = ipBytes[0] == 192 && ipBytes[1] == 168 ||
                         ipBytes[0] == 10 ||
                         (ipBytes[0] == 172 && ipBytes[1] >= 16 && ipBytes[1] <= 31);
        if (isPrivate) score += 30;

        // Prefer Wi-Fi, Mobile Hotspot, and USB Tethering (RNDIS)
        if (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
            score += 40;
        else if (descLower.Contains("rndis", StringComparison.Ordinal) ||
                 descLower.Contains("usb", StringComparison.Ordinal) ||
                 descLower.Contains("android", StringComparison.Ordinal))
            score += 35;
        else if (nic.NetworkInterfaceType == NetworkInterfaceType.Ethernet)
            score += 25;

        return score;
    }

    private static IPAddress ComputeDirectedBroadcast(IPAddress address, IPAddress? mask)
    {
        if (mask is null)
            return IPAddress.Broadcast;

        byte[] ipBytes = address.GetAddressBytes();
        byte[] maskBytes = mask.GetAddressBytes();
        if (ipBytes.Length != 4 || maskBytes.Length != 4)
            return IPAddress.Broadcast;

        byte[] broadcastBytes = new byte[4];
        for (int i = 0; i < 4; i++)
            broadcastBytes[i] = (byte)(ipBytes[i] | ~maskBytes[i]);

        return new IPAddress(broadcastBytes);
    }
}
