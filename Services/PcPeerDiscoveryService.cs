using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Clip2PC.Models;

namespace Clip2PC.Services;

/// <summary>
/// Discovers peer Windows PCs running Clip2PC on the same Wi-Fi or Windows Mobile Hotspot
/// via UDP port 8889 beacons and active Default Gateway TCP 8888 probing.
/// </summary>
public sealed class PcPeerDiscoveryService : IDisposable
{
    public const int DiscoveryPort = UdpDiscoveryBroadcaster.DiscoveryPort;
    private static readonly TimeSpan BeaconInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan GatewayProbeInterval = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan PeerExpiry = TimeSpan.FromSeconds(25);

    private readonly ConcurrentDictionary<string, PcPeerInfo> _peers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _lastReplySentUtc = new(StringComparer.Ordinal);
    private readonly object _peersLock = new();

    private CancellationTokenSource? _cts;
    private UdpClient? _udpListener;
    private bool _isEnabled = true;

    public string LocalDeviceId { get; set; } = string.Empty;
    public Func<string, bool>? IsIpConnectedCheck { get; set; }
    public bool IsEnabled => _isEnabled;

    public event Action? PeersChanged;

    public IReadOnlyList<PcPeerInfo> GetPeers()
    {
        if (!_isEnabled)
            return [];

        PruneExpiredPeers();
        lock (_peersLock)
        {
            return _peers.Values
                .OrderByDescending(p => NetworkHelper.IsSameSubnetAsLocal(p.IpAddress))
                .ThenByDescending(p => p.IsManual)
                .ThenBy(p => p.HostName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(p => p.IpAddress, StringComparer.Ordinal)
                .ToList();
        }
    }

    public void Start()
    {
        if (!_isEnabled || _cts is not null)
            return;

        _cts = new CancellationTokenSource();
        CancellationToken ct = _cts.Token;

        _ = Task.Run(() => RunUdpDiscoveryLoopAsync(ct), ct);
        _ = Task.Run(() => RunGatewayProbeLoopAsync(ct), ct);
    }

    public void SetEnabled(bool enabled)
    {
        if (_isEnabled == enabled)
            return;

        _isEnabled = enabled;
        if (!enabled)
        {
            StopLoops();
            _peers.Clear();
            _lastReplySentUtc.Clear();
            PeersChanged?.Invoke();
        }
        else
        {
            Start();
        }
    }

    public bool IsSelfPeer(string? hostName, string? ip, string? peerDeviceId)
    {
        if (!string.IsNullOrWhiteSpace(ip) && NetworkHelper.IsLocalAddress(ip))
            return true;

        if (!string.IsNullOrWhiteSpace(peerDeviceId) &&
            !string.IsNullOrWhiteSpace(LocalDeviceId) &&
            string.Equals(peerDeviceId, LocalDeviceId, StringComparison.Ordinal))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(hostName) &&
            hostName.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(ip) || NetworkHelper.IsLocalAddress(ip)))
        {
            return true;
        }

        return false;
    }

    public bool RegisterOrUpdatePeer(
        string hostName,
        string ip,
        int port,
        string source,
        bool isManual = false,
        string? peerDeviceId = null)
    {
        if (!_isEnabled)
            return false;

        string cleanIp = ip?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(cleanIp) || !IPAddress.TryParse(cleanIp, out _))
            return false;

        string? cleanDevId = string.IsNullOrWhiteSpace(peerDeviceId) ? null : peerDeviceId.Trim();
        if (IsSelfPeer(hostName, cleanIp, cleanDevId))
            return false;

        string resolvedHost = string.IsNullOrWhiteSpace(hostName) ? cleanIp : hostName.Trim();
        int resolvedPort = port > 0 ? port : WebSocketSyncServer.Port;
        bool changed = false;

        lock (_peersLock)
        {
            string? matchedKey = null;
            PcPeerInfo? existing = null;

            // 1. Primary deduplication by non-empty DeviceId (case-insensitive)
            if (cleanDevId is not null)
            {
                string idKey = $"id:{cleanDevId.ToLowerInvariant()}";
                if (_peers.TryGetValue(idKey, out existing))
                    matchedKey = idKey;
                else
                {
                    foreach (var kvp in _peers)
                    {
                        if (!string.IsNullOrWhiteSpace(kvp.Value.DeviceId) &&
                            kvp.Value.DeviceId.Equals(cleanDevId, StringComparison.OrdinalIgnoreCase))
                        {
                            matchedKey = kvp.Key;
                            existing = kvp.Value;
                            break;
                        }
                    }
                }
            }

            // 2. Fallback merge: find existing entry matching by IP, or keyless entry matching by HostName
            var extraKeysToRemove = new List<string>();
            foreach (var kvp in _peers)
            {
                if (matchedKey is not null && kvp.Key.Equals(matchedKey, StringComparison.OrdinalIgnoreCase))
                    continue;

                bool sameIp = kvp.Value.IpAddress.Equals(cleanIp, StringComparison.Ordinal);
                bool keylessHostMatch = string.IsNullOrWhiteSpace(kvp.Value.DeviceId) &&
                                        !IPAddress.TryParse(resolvedHost, out _) &&
                                        kvp.Value.HostName.Equals(resolvedHost, StringComparison.OrdinalIgnoreCase);

                bool canMergeOther = sameIp || keylessHostMatch;
                if (!canMergeOther)
                    continue;

                // Never merge two genuinely distinct non-empty DeviceIds just by hostname
                if (cleanDevId is not null &&
                    !string.IsNullOrWhiteSpace(kvp.Value.DeviceId) &&
                    !kvp.Value.DeviceId.Equals(cleanDevId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (existing is null)
                {
                    matchedKey = kvp.Key;
                    existing = kvp.Value;
                }
                else
                {
                    // Absorb duplicate fallback entry into the primary DeviceId entry
                    extraKeysToRemove.Add(kvp.Key);
                    if (kvp.Value.IsManual) existing.IsManual = true;
                    changed = true;
                }
            }

            foreach (string extra in extraKeysToRemove)
                _peers.TryRemove(extra, out _);

            string targetKey = cleanDevId is not null
                ? $"id:{cleanDevId.ToLowerInvariant()}"
                : (matchedKey ?? $"ip:{cleanIp}");

            if (existing is null)
            {
                _peers[targetKey] = new PcPeerInfo
                {
                    HostName = resolvedHost,
                    IpAddress = cleanIp,
                    Port = resolvedPort,
                    DeviceId = cleanDevId,
                    Source = source,
                    LastSeenUtc = DateTime.UtcNow,
                    IsManual = isManual
                };
                changed = true;
            }
            else
            {
                if (cleanDevId is not null && !string.Equals(existing.DeviceId, cleanDevId, StringComparison.OrdinalIgnoreCase))
                {
                    existing.DeviceId = cleanDevId;
                    changed = true;
                }

                // Prefer real hostname over raw IP string when updating
                if (!IPAddress.TryParse(resolvedHost, out _) &&
                    (IPAddress.TryParse(existing.HostName, out _) || !existing.HostName.Equals(resolvedHost, StringComparison.Ordinal)))
                {
                    existing.HostName = resolvedHost;
                    changed = true;
                }

                if (existing.Port != resolvedPort)
                {
                    existing.Port = resolvedPort;
                    changed = true;
                }

                if (isManual && !existing.IsManual)
                {
                    existing.IsManual = true;
                    changed = true;
                }

                if (!existing.IpAddress.Equals(cleanIp, StringComparison.Ordinal))
                {
                    if (ShouldReplaceIp(existing.IpAddress, existing.Source, cleanIp, source, isManual))
                    {
                        existing.IpAddress = cleanIp;
                        existing.Source = source;
                        changed = true;
                    }
                }
                else
                {
                    existing.Source = source;
                }

                existing.LastSeenUtc = DateTime.UtcNow;

                if (matchedKey is not null && !matchedKey.Equals(targetKey, StringComparison.OrdinalIgnoreCase))
                {
                    _peers.TryRemove(matchedKey, out _);
                    _peers[targetKey] = existing;
                    changed = true;
                }
            }
        }

        if (changed)
            PeersChanged?.Invoke();

        return true;
    }

    private bool ShouldReplaceIp(string existingIp, string existingSource, string candidateIp, string candidateSource, bool isManual)
    {
        bool existingSameSubnet = NetworkHelper.IsSameSubnetAsLocal(existingIp);
        bool candidateSameSubnet = NetworkHelper.IsSameSubnetAsLocal(candidateIp);

        // Never let a cross-subnet IP overwrite an already-known same-subnet IP
        if (existingSameSubnet && !candidateSameSubnet)
            return false;

        // Always upgrade cross-subnet -> same-subnet
        if (!existingSameSubnet && candidateSameSubnet)
            return true;

        int existingScore = ComputeIpPriorityTier(existingIp, existingSource);
        int candidateScore = ComputeIpPriorityTier(candidateIp, candidateSource) + (isManual ? 1 : 0);
        return candidateScore > existingScore;
    }

    private int ComputeIpPriorityTier(string ip, string source)
    {
        int score = 0;
        if (NetworkHelper.IsSameSubnetAsLocal(ip))
            score += 100;
        if (IsIpConnectedCheck?.Invoke(ip) == true)
            score += 50;
        if (source.Equals("Gateway", StringComparison.OrdinalIgnoreCase) ||
            source.Equals("Persistent", StringComparison.OrdinalIgnoreCase))
        {
            score += 20;
        }
        return score;
    }

    public async Task TriggerDiscoveryAsync()
    {
        if (!_isEnabled)
            return;

        try
        {
            using var udp = new UdpClient { EnableBroadcast = true };
            await SendPcBeaconBatchAsync(udp);
        }
        catch
        {
            // Ignore transient network errors
        }

        await ProbeGatewaysOnceAsync(_cts?.Token ?? CancellationToken.None);
    }

    private async Task RunUdpDiscoveryLoopAsync(CancellationToken ct)
    {
        try
        {
            _udpListener = new UdpClient();
            _udpListener.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _udpListener.Client.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));
            _udpListener.EnableBroadcast = true;

            _ = Task.Run(() => ReceiveUdpLoopAsync(_udpListener, ct), ct);
        }
        catch
        {
            _udpListener?.Dispose();
            _udpListener = new UdpClient { EnableBroadcast = true };
        }

        using var timer = new PeriodicTimer(BeaconInterval);
        await SendPcBeaconBatchAsync(_udpListener);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(ct))
                    break;

                await SendPcBeaconBatchAsync(_udpListener);
                PruneExpiredPeers();
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Keep beacon loop alive
            }
        }
    }

    private async Task ReceiveUdpLoopAsync(UdpClient udp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                UdpReceiveResult result = await udp.ReceiveAsync(ct);
                if (!_isEnabled)
                    continue;

                string json = Encoding.UTF8.GetString(result.Buffer);
                if (string.IsNullOrWhiteSpace(json) || !json.Contains("\"pc_peer\"", StringComparison.Ordinal))
                    continue;

                using JsonDocument doc = JsonDocument.Parse(json);
                JsonElement root = doc.RootElement;
                if (!root.TryGetProperty("type", out JsonElement typeEl) ||
                    typeEl.GetString() != "pc_peer")
                {
                    continue;
                }

                string senderIp = result.RemoteEndPoint.Address.ToString();
                string hostName = root.TryGetProperty("hostName", out JsonElement hostEl)
                    ? hostEl.GetString() ?? senderIp
                    : senderIp;

                string payloadIp = root.TryGetProperty("ip", out JsonElement ipEl) &&
                                   !string.IsNullOrWhiteSpace(ipEl.GetString())
                    ? ipEl.GetString()!.Trim()
                    : senderIp;

                string ip = NetworkHelper.IsSameSubnetAsLocal(senderIp) &&
                            !NetworkHelper.IsSameSubnetAsLocal(payloadIp)
                    ? senderIp
                    : payloadIp;

                string? peerDeviceId = root.TryGetProperty("deviceId", out JsonElement devEl)
                    ? devEl.GetString()
                    : null;

                int port = root.TryGetProperty("port", out JsonElement portEl) && portEl.TryGetInt32(out int p)
                    ? p
                    : WebSocketSyncServer.Port;

                if (NetworkHelper.IsLocalAddress(ip) ||
                    NetworkHelper.IsLocalAddress(senderIp) ||
                    NetworkHelper.IsLocalAddress(payloadIp) ||
                    IsSelfPeer(hostName, ip, peerDeviceId))
                {
                    continue;
                }

                if (RegisterOrUpdatePeer(hostName, ip, port, "UDP", isManual: false, peerDeviceId: peerDeviceId))
                    await ReplyUnicastBeaconAsync(udp, result.RemoteEndPoint.Address);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                // Ignore malformed packets
            }
        }
    }

    private async Task ReplyUnicastBeaconAsync(UdpClient udp, IPAddress remoteIp)
    {
        string key = remoteIp.ToString();
        DateTime now = DateTime.UtcNow;
        if (_lastReplySentUtc.TryGetValue(key, out DateTime last) && (now - last).TotalMilliseconds < 1500)
            return;

        _lastReplySentUtc[key] = now;

        string localIp = NetworkHelper.GetMatchingLocalInterfaceIp(remoteIp) ?? NetworkHelper.GetPrimaryLocalIp();
        byte[] payload = BuildPcPeerPayload(Environment.MachineName, localIp, WebSocketSyncServer.Port, LocalDeviceId);
        try
        {
            await udp.SendAsync(payload, new IPEndPoint(remoteIp, DiscoveryPort));
        }
        catch
        {
            // Ignore unicast reply failure
        }
    }

    private async Task SendPcBeaconBatchAsync(UdpClient udp)
    {
        IReadOnlyList<(IPAddress InterfaceIp, IPAddress SubnetMask, IPAddress BroadcastIp)> interfaces =
            NetworkHelper.GetActiveIPv4Interfaces();
        string hostName = Environment.MachineName;

        foreach (var (ifaceIp, _, broadcastIp) in interfaces)
        {
            byte[] payload = BuildPcPeerPayload(hostName, ifaceIp.ToString(), WebSocketSyncServer.Port, LocalDeviceId);
            try
            {
                await udp.SendAsync(payload, new IPEndPoint(broadcastIp, DiscoveryPort));
            }
            catch
            {
                // Ignore per-interface send failure
            }
        }
    }

    private async Task RunGatewayProbeLoopAsync(CancellationToken ct)
    {
        await ProbeGatewaysOnceAsync(ct);

        using var timer = new PeriodicTimer(GatewayProbeInterval);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(ct))
                    break;

                await ProbeGatewaysOnceAsync(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Keep probing
            }
        }
    }

    private async Task ProbeGatewaysOnceAsync(CancellationToken ct)
    {
        if (!_isEnabled)
            return;

        IReadOnlyList<(IPAddress GatewayIp, IPAddress LocalIp)> gateways = NetworkHelper.GetActiveGatewayEndpoints();
        foreach (var (gwIp, localIp) in gateways)
        {
            if (ct.IsCancellationRequested || !_isEnabled)
                break;

            string gwStr = gwIp.ToString();
            if (NetworkHelper.IsLocalAddress(gwStr))
                continue;

            await ProbePeerWebSocketAsync(gwStr, WebSocketSyncServer.Port, localIp.ToString(), ct);
        }
    }

    private async Task ProbePeerWebSocketAsync(string targetIp, int port, string localIp, CancellationToken ct)
    {
        if (NetworkHelper.IsLocalAddress(targetIp))
            return;

        try
        {
            using (var tcp = new TcpClient())
            {
                using var tcpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                tcpCts.CancelAfter(550);
                await tcp.ConnectAsync(targetIp, port, tcpCts.Token);
            }

            using var ws = new ClientWebSocket();
            ws.Options.SetRequestHeader("X-Clip2PC-Device-Type", "pc");

            using var wsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wsCts.CancelAfter(1500);
            await ws.ConnectAsync(new Uri($"ws://{targetIp}:{port}/"), wsCts.Token);

            var hello = new ClipPacket
            {
                Type = "pc_hello",
                Id = Guid.NewGuid().ToString("N"),
                OriginId = string.IsNullOrWhiteSpace(LocalDeviceId) ? null : LocalDeviceId,
                DeviceName = Environment.MachineName,
                Text = localIp,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };
            byte[] helloBytes = Encoding.UTF8.GetBytes(hello.ToJson());
            await ws.SendAsync(helloBytes, WebSocketMessageType.Text, true, wsCts.Token);

            byte[] recvBuf = new byte[4096];
            WebSocketReceiveResult result = await ws.ReceiveAsync(recvBuf, wsCts.Token);
            if (result.MessageType == WebSocketMessageType.Text && result.Count > 0)
            {
                string ackJson = Encoding.UTF8.GetString(recvBuf, 0, result.Count);
                ClipPacket? ack = ClipPacket.TryParse(ackJson);
                if (ack is not null && ack.Type.Equals("pc_hello_ack", StringComparison.OrdinalIgnoreCase))
                {
                    string host = string.IsNullOrWhiteSpace(ack.DeviceName) ? targetIp : ack.DeviceName;
                    RegisterOrUpdatePeer(host, targetIp, port, "Gateway", isManual: false, peerDeviceId: ack.OriginId);
                }
            }

            try
            {
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Probe done", CancellationToken.None);
            }
            catch
            {
                // Ignore close race
            }
        }
        catch
        {
            // Target gateway is not running Clip2PC
        }
    }

    private void PruneExpiredPeers()
    {
        DateTime cutoff = DateTime.UtcNow - PeerExpiry;
        bool removedAny = false;

        foreach (var kvp in _peers)
        {
            if (!kvp.Value.IsManual && kvp.Value.LastSeenUtc < cutoff)
            {
                if (_peers.TryRemove(kvp.Key, out _))
                    removedAny = true;
            }
        }

        if (removedAny)
            PeersChanged?.Invoke();
    }

    private static byte[] BuildPcPeerPayload(string hostName, string ip, int port, string? deviceId)
    {
        string json = JsonSerializer.Serialize(new
        {
            type = "pc_peer",
            hostName,
            port,
            ip,
            deviceId = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId
        });
        return Encoding.UTF8.GetBytes(json);
    }

    private void StopLoops()
    {
        _cts?.Cancel();
        try { _udpListener?.Close(); } catch { }
        _udpListener?.Dispose();
        _udpListener = null;
        _cts?.Dispose();
        _cts = null;
    }

    public void Dispose()
    {
        StopLoops();
    }
}
