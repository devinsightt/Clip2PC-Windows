using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Clip2PC.Services;

/// <summary>
/// Broadcasts a UDP discovery packet every 2 seconds on port 8889 across
/// active IPv4 subnets so the Android app auto-discovers the PC over Wi-Fi,
/// Mobile Hotspot, or USB Tethering.
/// </summary>
public sealed class UdpDiscoveryBroadcaster : IDisposable
{
    public const int DiscoveryPort = 8889;
    private static readonly TimeSpan BroadcastInterval = TimeSpan.FromSeconds(2);

    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    public bool IsRunning { get; private set; }
    public string? LastError { get; private set; }

    public void Start()
    {
        if (_cts is not null)
            return;

        _cts = new CancellationTokenSource();
        IsRunning = true;
        _loopTask = Task.Run(() => BroadcastLoopAsync(_cts.Token));
    }

    public void SetEnabled(bool enabled)
    {
        if (enabled)
        {
            Start();
        }
        else
        {
            IsRunning = false;
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
        }
    }

    private async Task BroadcastLoopAsync(CancellationToken ct)
    {
        using var udp = new UdpClient();
        udp.EnableBroadcast = true;

        using var timer = new PeriodicTimer(BroadcastInterval);

        // Send first beacon immediately on startup, then every 2s
        await SendBeaconBatchAsync(udp);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(ct))
                    break;

                await SendBeaconBatchAsync(udp);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
            }
        }
    }

    private async Task SendBeaconBatchAsync(UdpClient udp)
    {
        IReadOnlyList<NetworkEndpointInfo> endpoints = NetworkHelper.GetActiveIPv4Endpoints();
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string hostName = Environment.MachineName;

        var sentTargets = new HashSet<IPAddress>();

        foreach (NetworkEndpointInfo ep in endpoints)
        {
            byte[] payload = BuildDiscoveryPayload(hostName, ep.Address.ToString(), nowMs);

            if (sentTargets.Add(ep.BroadcastAddress))
            {
                try
                {
                    await udp.SendAsync(payload, new IPEndPoint(ep.BroadcastAddress, DiscoveryPort));
                }
                catch (Exception ex)
                {
                    LastError = ex.Message;
                }
            }
        }

        // Also send primary IP to global limited broadcast 255.255.255.255:8889
        string primaryIp = endpoints.Count > 0 ? endpoints[0].Address.ToString() : "127.0.0.1";
        byte[] globalPayload = BuildDiscoveryPayload(hostName, primaryIp, nowMs);
        try
        {
            await udp.SendAsync(globalPayload, new IPEndPoint(IPAddress.Broadcast, DiscoveryPort));
            LastError = null;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
        }
    }

    private static byte[] BuildDiscoveryPayload(string machineName, string ip, long timestampMs)
    {
        string json = JsonSerializer.Serialize(new
        {
            service = "clip2pc",
            name = machineName,
            ip,
            port = WebSocketSyncServer.Port,
            timestamp = timestampMs
        });
        return Encoding.UTF8.GetBytes(json);
    }

    public void Dispose()
    {
        IsRunning = false;
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
    }
}
