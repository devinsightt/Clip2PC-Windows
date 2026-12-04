using System.Text.Json;
using System.Text.Json.Serialization;

namespace Clip2PC.Models;

/// <summary>
/// Matches Android's ClipPacket.kt schema exactly.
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

    public static ClipPacket CreateText(string text, string? deviceName = null) => new()
    {
        Type = "text",
        Id = Guid.NewGuid().ToString("N"),
        Text = text,
        Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        DeviceName = deviceName ?? Environment.MachineName
    };

    public static ClipPacket CreatePong(string? id = null) => new()
    {
        Type = "pong",
        Id = id,
        Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        DeviceName = Environment.MachineName
    };

    public static ClipPacket CreateFileMeta(string fileName, long byteSize, string? mimeType = null) => new()
    {
        Type = "file_meta",
        Id = Guid.NewGuid().ToString("N"),
        FileName = fileName,
        ByteSize = byteSize,
        MimeType = mimeType,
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
