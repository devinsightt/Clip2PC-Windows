using System.Text.Json;
using System.Text.Json.Serialization;

namespace Clip2PC.Models;

/// <summary>
/// Matches Android's ClipPacket.kt schema and adds optional 3-way relay metadata
/// (msgId, originId, hop) omitted when null for backward compatibility.
/// </summary>
public sealed class ClipPacket
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("text")]
    public string? Text { get; set; }

    [JsonPropertyName("mimeType")]
    public string? MimeType { get; set; }

    [JsonPropertyName("fileName")]
    public string? FileName { get; set; }

    [JsonPropertyName("byteSize")]
    public long? ByteSize { get; set; }

    [JsonPropertyName("timestamp")]
    public long Timestamp { get; set; }

    [JsonPropertyName("deviceName")]
    public string? DeviceName { get; set; }

    // Optional 3-way PC relay metadata (null on Phone packets for backward compatibility)
    [JsonPropertyName("msgId")]
    public string? MsgId { get; set; }

    [JsonPropertyName("originId")]
    public string? OriginId { get; set; }

    [JsonPropertyName("hop")]
    public int? Hop { get; set; }

    [JsonPropertyName("relayTarget")]
    public string? RelayTarget { get; set; }

    public static ClipPacket CreateText(
        string text,
        string? deviceName = null,
        string? msgId = null,
        string? originId = null,
        int? hop = null) => new()
    {
        Type = "text",
        Id = msgId ?? Guid.NewGuid().ToString("N"),
        Text = text,
        Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        DeviceName = deviceName ?? Environment.MachineName,
        MsgId = msgId,
        OriginId = originId,
        Hop = hop
    };

    public static ClipPacket CreatePong(string? id = null) => new()
    {
        Type = "pong",
        Id = id,
        Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        DeviceName = Environment.MachineName
    };

    public static ClipPacket CreateFileMeta(
        string fileName,
        long byteSize,
        string? mimeType = null,
        string? id = null,
        string? relayTarget = null,
        string? originId = null,
        int? hop = null) => new()
    {
        Type = "file_meta",
        Id = id ?? Guid.NewGuid().ToString("N"),
        FileName = fileName,
        ByteSize = byteSize,
        MimeType = mimeType,
        Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        DeviceName = Environment.MachineName,
        RelayTarget = relayTarget,
        OriginId = originId,
        Hop = hop
    };

    public static ClipPacket CreateRelayAck(string? id, string? fileName, long? byteSize = null) => new()
    {
        Type = "relay_ack",
        Id = id,
        FileName = fileName,
        ByteSize = byteSize,
        Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        DeviceName = Environment.MachineName
    };

    public static ClipPacket CreateRelayError(string? id, string? fileName, string error) => new()
    {
        Type = "relay_error",
        Id = id,
        FileName = fileName,
        Text = error,
        Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        DeviceName = Environment.MachineName
    };

    public static ClipPacket CreateClipImageMeta(string msgId, string originId, int hop, long byteSize) => new()
    {
        Type = "clip_img_meta",
        Id = msgId,
        MsgId = msgId,
        OriginId = originId,
        Hop = hop,
        ByteSize = byteSize,
        MimeType = "image/png",
        Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        DeviceName = Environment.MachineName
    };

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public static ClipPacket? TryParse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            var packet = JsonSerializer.Deserialize<ClipPacket>(json, JsonOptions);
            if (packet is null || string.IsNullOrEmpty(packet.Type))
                return null;
            return packet;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
