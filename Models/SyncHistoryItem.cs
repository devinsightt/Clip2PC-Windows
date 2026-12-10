namespace Clip2PC.Models;

public enum SyncDirection
{
    Outgoing,
    Incoming
}

public enum SyncContentKind
{
    Text,
    Image,
    File
}

public sealed class SyncHistoryItem
{
    public required SyncDirection Direction { get; init; }
    public required SyncContentKind Kind { get; init; }
    public required string Preview { get; init; }
    public required string Transport { get; init; }
    public required DateTime Timestamp { get; init; }
    public string? RouteLabel { get; init; }
    public string? FilePath { get; init; }

    public string DirectionLabel => !string.IsNullOrWhiteSpace(RouteLabel)
        ? RouteLabel
        : (Direction == SyncDirection.Outgoing ? "PC -> PHONE" : "PHONE -> PC");

    public string TimeLabel => Timestamp.ToString("HH:mm:ss");
    public string MetaLabel => $"{DirectionLabel} • {Transport} • {TimeLabel}";
}
