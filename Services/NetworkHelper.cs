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

    /// <summary>
    /// Returns active non-loopback/non-APIPA IPv4 interfaces with their subnet mask
    /// and directed broadcast address, ordered by adapter priority.
    /// </summary>
    public static IReadOnlyList<(IPAddress InterfaceIp, IPAddress SubnetMask, IPAddress BroadcastIp)> GetActiveIPv4Interfaces()
    {
        var candidates = new List<(IPAddress InterfaceIp, IPAddress SubnetMask, IPAddress BroadcastIp, int Priority)>();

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
                    if (bytes[0] == 127 || (bytes[0] == 169 && bytes[1] == 254))
                        continue;

                    IPAddress mask = uni.IPv4Mask ?? IPAddress.Parse("255.255.255.0");
                    IPAddress broadcast = ComputeDirectedBroadcast(uni.Address, mask);
                    int priority = ComputePriority(nic, descLower, isVirtual, hasGateway, bytes);
                    candidates.Add((uni.Address, mask, broadcast, priority));
                }
            }
        }
        catch
        {
            // Ignore transient NIC enumeration issues
        }

        return candidates
            .OrderByDescending(c => c.Priority)
            .ThenBy(c => c.InterfaceIp.ToString(), StringComparer.Ordinal)
            .Select(c => (c.InterfaceIp, c.SubnetMask, c.BroadcastIp))
            .ToList();
    }

    public static bool IsSameSubnetAsLocal(string? ip)
    {
        if (string.IsNullOrWhiteSpace(ip) || !IPAddress.TryParse(ip.Trim(), out IPAddress? parsed))
            return false;

        if (parsed.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(parsed))
            return false;

        byte[] remoteBytes = parsed.GetAddressBytes();
        if (remoteBytes.Length != 4)
            return false;

        foreach (var (ifaceIp, mask, _) in GetActiveIPv4Interfaces())
        {
            if (IsInSameSubnet(remoteBytes, ifaceIp, mask))
                return true;
        }

        return false;
    }

    public static string? GetMatchingLocalInterfaceIp(IPAddress remoteAddress)
    {
        if (remoteAddress.AddressFamily != AddressFamily.InterNetwork)
            return null;

        byte[] remoteBytes = remoteAddress.GetAddressBytes();
        if (remoteBytes.Length != 4)
            return null;

        foreach (var (ifaceIp, mask, _) in GetActiveIPv4Interfaces())
        {
            if (IsInSameSubnet(remoteBytes, ifaceIp, mask))
                return ifaceIp.ToString();
        }

        return null;
    }

    private static bool IsInSameSubnet(byte[] remoteBytes, IPAddress localIp, IPAddress mask)
    {
        byte[] localBytes = localIp.GetAddressBytes();
        byte[] maskBytes = mask.GetAddressBytes();
        if (localBytes.Length != 4 || maskBytes.Length != 4)
            return false;

        for (int i = 0; i < 4; i++)
        {
            if ((remoteBytes[i] & maskBytes[i]) != (localBytes[i] & maskBytes[i]))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Returns every IPv4 address bound to any local network interface
    /// (Wi-Fi, Ethernet, Windows Mobile Hotspot 192.168.137.1, loopback, virtual adapters, etc.).
    /// </summary>
    public static IReadOnlySet<string> GetAllLocalIPv4Addresses()
    {
        var addresses = new HashSet<string>(StringComparer.Ordinal)
        {
            "127.0.0.1",
            "0.0.0.0"
        };

        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                try
                {
                    foreach (UnicastIPAddressInformation uni in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (uni.Address.AddressFamily == AddressFamily.InterNetwork)
                            addresses.Add(uni.Address.ToString());
                    }
                }
                catch
                {
                    // Skip unreadable interface
                }
            }

            foreach (IPAddress addr in Dns.GetHostAddresses(Environment.MachineName))
            {
                if (addr.AddressFamily == AddressFamily.InterNetwork)
                    addresses.Add(addr.ToString());
            }
        }
        catch
        {
            // Ignore transient DNS/NIC lookup errors
        }

        return addresses;
    }

    public static bool IsLocalAddress(string? ipOrHost)
    {
        if (string.IsNullOrWhiteSpace(ipOrHost))
            return false;

        string candidate = ipOrHost.Trim();
        if (candidate.StartsWith("ws://", StringComparison.OrdinalIgnoreCase))
            candidate = candidate[5..];
        else if (candidate.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
            candidate = candidate[6..];
        candidate = candidate.TrimEnd('/');

        int colonIdx = candidate.IndexOf(':');
        if (colonIdx > 0)
            candidate = candidate[..colonIdx];

        if (candidate.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            candidate.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase) ||
            candidate.Equals($"{Environment.MachineName}.local", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        IReadOnlySet<string> localIps = GetAllLocalIPv4Addresses();

        if (IPAddress.TryParse(candidate, out IPAddress? parsed))
            return IPAddress.IsLoopback(parsed) || localIps.Contains(parsed.ToString());

        try
        {
            foreach (IPAddress resolved in Dns.GetHostAddresses(candidate))
            {
                if (resolved.AddressFamily == AddressFamily.InterNetwork &&
                    (IPAddress.IsLoopback(resolved) || localIps.Contains(resolved.ToString())))
                {
                    return true;
                }
            }
        }
        catch
        {
            // Unresolvable host is not local
        }

        return false;
    }

    public static bool IsLocalIpAddress(string ip) => IsLocalAddress(ip);

    public static IReadOnlyList<(IPAddress GatewayIp, IPAddress LocalIp)> GetActiveGatewayEndpoints()
    {
        var results = new List<(IPAddress, IPAddress)>();
        var seenGateways = new HashSet<IPAddress>();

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
                if (VirtualKeywords.Any(k => descLower.Contains(k, StringComparison.Ordinal)))
                    continue;

                IPInterfaceProperties ipProps = nic.GetIPProperties();
                IPAddress? localIp = ipProps.UnicastAddresses
                    .FirstOrDefault(u => u.Address.AddressFamily == AddressFamily.InterNetwork &&
                                         !IPAddress.IsLoopback(u.Address) &&
                                         u.Address.GetAddressBytes()[0] != 169)?.Address;

                if (localIp is null)
                    continue;

                foreach (GatewayIPAddressInformation gw in ipProps.GatewayAddresses)
                {
                    if (gw.Address.AddressFamily != AddressFamily.InterNetwork ||
                        IPAddress.IsLoopback(gw.Address) ||
                        gw.Address.Equals(IPAddress.Any))
                    {
                        continue;
                    }

                    if (seenGateways.Add(gw.Address))
                        results.Add((gw.Address, localIp));
                }
            }
        }
        catch
        {
            // Ignore transient NIC enumeration issues
        }

        return results;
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
