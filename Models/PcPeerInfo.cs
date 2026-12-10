namespace Clip2PC.Models;

public sealed class PcPeerInfo
{
    public required string HostName { get; set; }
    public required string IpAddress { get; set; }
    public int Port { get; set; } = 8888;
    public string? DeviceId { get; set; }
    public string Source { get; set; } = "UDP";
    public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;
    public bool IsManual { get; set; }

    public string Endpoint => $"{IpAddress}:{Port}";
    public string DisplayLabel => string.IsNullOrWhiteSpace(HostName) || HostName == IpAddress
        ? Endpoint
        : $"{HostName} ({IpAddress})";
}
