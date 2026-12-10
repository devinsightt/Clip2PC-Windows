using System.Buffers;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using Clip2PC.Models;

namespace Clip2PC.Services;

/// <summary>
/// Persistent full-duplex ClientWebSocket link to the selected active Peer PC
/// for real-time 3-way clipboard sync with auto-reconnect and duplicate-link avoidance.
/// </summary>
public sealed class PcPeerSyncSession : IDisposable
{
    private const int MaxPayloadBytes = 20 * 1024 * 1024;
    private readonly string _localDeviceId;
    private readonly Func<string, bool> _hasInboundPcSession;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly object _configLock = new();

    private CancellationTokenSource? _loopCts;
    private ClientWebSocket? _activeSocket;
    private string? _targetIp;
    private int _targetPort = WebSocketSyncServer.Port;
    private bool _enabled;
    private string? _peerDeviceId;

    public bool IsConnected => _activeSocket?.State == WebSocketState.Open;
    public string? TargetIp => _targetIp;
    public string? ConnectedPeerDeviceId => _peerDeviceId;

    public event Action<ClipPacket, string>? TextPacketReceived;
    public event Action<byte[], string, ClipPacket?>? ImageReceived;
    public event Action<string, string, int>? PeerIdentified;
    public event Action? ConnectionStateChanged;

    public PcPeerSyncSession(string localDeviceId, Func<string, bool> hasInboundPcSession)
    {
        _localDeviceId = localDeviceId;
        _hasInboundPcSession = hasInboundPcSession;
    }

    public void Configure(string? peerIp, int peerPort, bool enabled)
    {
        lock (_configLock)
        {
            string? cleanIp = string.IsNullOrWhiteSpace(peerIp) ? null : peerIp.Trim();
            int cleanPort = peerPort > 0 ? peerPort : WebSocketSyncServer.Port;

            if (_enabled == enabled &&
                string.Equals(_targetIp, cleanIp, StringComparison.Ordinal) &&
                _targetPort == cleanPort)
            {
                return;
            }

            _enabled = enabled;
            _targetIp = cleanIp;
            _targetPort = cleanPort;

            RestartLoopLocked();
        }
    }

    private void RestartLoopLocked()
    {
        _loopCts?.Cancel();
        _loopCts?.Dispose();
        _loopCts = null;

        try { _activeSocket?.Abort(); } catch { }
        _activeSocket?.Dispose();
        _activeSocket = null;
        _peerDeviceId = null;

        ConnectionStateChanged?.Invoke();

        if (!_enabled || string.IsNullOrWhiteSpace(_targetIp) || NetworkHelper.IsLocalAddress(_targetIp))
            return;

        _loopCts = new CancellationTokenSource();
        CancellationToken ct = _loopCts.Token;
        string ip = _targetIp;
        int port = _targetPort;
        _ = Task.Run(() => RunPersistentLoopAsync(ip, port, ct), ct);
    }

    public async Task<bool> SendTextPacketAsync(ClipPacket packet)
    {
        ClientWebSocket? ws = _activeSocket;
        if (ws is null || ws.State != WebSocketState.Open)
            return false;

        byte[] payload = Encoding.UTF8.GetBytes(packet.ToJson());
        await _sendLock.WaitAsync();
        try
        {
            if (ws.State != WebSocketState.Open)
                return false;

            await ws.SendAsync(payload, WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async Task<bool> SendImageAsync(byte[] pngBytes, string msgId, string originId, int hop)
    {
        ClientWebSocket? ws = _activeSocket;
        if (ws is null || ws.State != WebSocketState.Open || pngBytes.Length == 0)
            return false;

        byte[] metaBytes = Encoding.UTF8.GetBytes(
            ClipPacket.CreateClipImageMeta(msgId, originId, hop, pngBytes.Length).ToJson());

        await _sendLock.WaitAsync();
        try
        {
            if (ws.State != WebSocketState.Open)
                return false;

            await ws.SendAsync(metaBytes, WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
            await ws.SendAsync(pngBytes, WebSocketMessageType.Binary, endOfMessage: true, CancellationToken.None);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task RunPersistentLoopAsync(string peerIp, int peerPort, CancellationToken ct)
    {
        int retryDelayMs = 2000;

        while (!ct.IsCancellationRequested)
        {
            // Avoid duplicate simultaneous outbound/inbound links for the same peer IP
            if (NetworkHelper.IsLocalAddress(peerIp) || _hasInboundPcSession(peerIp))
            {
                await Task.Delay(2000, ct);
                continue;
            }

            ClientWebSocket? ws = null;
            try
            {
                ws = new ClientWebSocket();
                ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(25);
                ws.Options.SetRequestHeader("X-Clip2PC-Device-Type", "pc");

                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectCts.CancelAfter(TimeSpan.FromSeconds(4));

                await ws.ConnectAsync(new Uri($"ws://{peerIp}:{peerPort}/"), connectCts.Token);

                // Re-check right after connect in case peer connected inbound simultaneously
                if (_hasInboundPcSession(peerIp))
                {
                    await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Duplicate", CancellationToken.None);
                    await Task.Delay(2000, ct);
                    continue;
                }

                _activeSocket = ws;
                retryDelayMs = 2000;

                var hello = new ClipPacket
                {
                    Type = "pc_hello",
                    Id = Guid.NewGuid().ToString("N"),
                    OriginId = _localDeviceId,
                    DeviceName = Environment.MachineName,
                    Text = NetworkHelper.GetPrimaryLocalIp(),
                    Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                };
                byte[] helloBytes = Encoding.UTF8.GetBytes(hello.ToJson());
                await ws.SendAsync(helloBytes, WebSocketMessageType.Text, true, ct);

                ConnectionStateChanged?.Invoke();

                await ReceiveLoopAsync(ws, peerIp, peerPort, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Auto-reconnect on transient network drop
            }
            finally
            {
                if (ReferenceEquals(_activeSocket, ws))
                    _activeSocket = null;
                _peerDeviceId = null;
                ws?.Dispose();
                ConnectionStateChanged?.Invoke();
            }

            if (ct.IsCancellationRequested)
                break;

            try
            {
                await Task.Delay(retryDelayMs, ct);
                retryDelayMs = Math.Min(6000, retryDelayMs + 1500);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, string peerIp, int peerPort, CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        ClipPacket? pendingImageMeta = null;

        try
        {
            using var ms = new MemoryStream();

            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                ms.SetLength(0);
                WebSocketReceiveResult result;
                bool oversized = false;

                do
                {
                    result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        if (ws.State == WebSocketState.CloseReceived)
                            await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closing", CancellationToken.None);
                        return;
                    }

                    if (!oversized)
                    {
                        if (ms.Length + result.Count > MaxPayloadBytes)
                            oversized = true;
                        else
                            ms.Write(buffer, 0, result.Count);
                    }
                }
                while (!result.EndOfMessage);

                if (oversized)
                    continue;

                try
                {
                    if (result.MessageType == WebSocketMessageType.Text)
                    {
                        string json = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                        ClipPacket? packet = ClipPacket.TryParse(json);
                        if (packet is null)
                            continue;

                        if (packet.Type.Equals("pc_hello_ack", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!string.IsNullOrWhiteSpace(packet.OriginId) &&
                                string.Equals(packet.OriginId, _localDeviceId, StringComparison.Ordinal))
                            {
                                // Self-device detected: close self-looped connection immediately
                                await ws.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "Self peer rejected", CancellationToken.None);
                                return;
                            }

                            _peerDeviceId = packet.OriginId;
                            string host = string.IsNullOrWhiteSpace(packet.DeviceName) ? peerIp : packet.DeviceName;
                            PeerIdentified?.Invoke(host, peerIp, peerPort);
                        }
                        else if (packet.Type.Equals("ping", StringComparison.OrdinalIgnoreCase))
                        {
                            byte[] pongBytes = Encoding.UTF8.GetBytes(ClipPacket.CreatePong(packet.Id).ToJson());
                            await _sendLock.WaitAsync(ct);
                            try
                            {
                                if (ws.State == WebSocketState.Open)
                                    await ws.SendAsync(pongBytes, WebSocketMessageType.Text, true, ct);
                            }
                            finally
                            {
                                _sendLock.Release();
                            }
                        }
                        else if (packet.Type.Equals("clip_img_meta", StringComparison.OrdinalIgnoreCase))
                        {
                            pendingImageMeta = packet;
                        }
                        else if (packet.Type.Equals("text", StringComparison.OrdinalIgnoreCase) &&
                                 !string.IsNullOrEmpty(packet.Text))
                        {
                            TextPacketReceived?.Invoke(packet, peerIp);
                        }
                    }
                    else if (result.MessageType == WebSocketMessageType.Binary && ms.Length > 0)
                    {
                        byte[] imgBytes = ms.ToArray();
                        ClipPacket? meta = pendingImageMeta;
                        pendingImageMeta = null;
                        ImageReceived?.Invoke(imgBytes, peerIp, meta);
                    }
                }
                catch
                {
                    // Keep persistent link alive on malformed payload
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public void Dispose()
    {
        _loopCts?.Cancel();
        _loopCts?.Dispose();
        _loopCts = null;

        try { _activeSocket?.Abort(); } catch { }
        _activeSocket?.Dispose();
        _activeSocket = null;
        _sendLock.Dispose();
    }
}

/// <summary>
/// Lightweight ClientWebSocket sender for PC-to-PC file and text transfers
/// over Wi-Fi or Windows Mobile Hotspot using Clip2PC's existing WS protocol.
/// </summary>
public static class PcPeerTransferService
{
    private const int ChunkSize = 64 * 1024;

    public static Task<(bool Success, int FilesSent, string? Error)> SendFilesAsync(
        string peerIp,
        int peerPort,
        IReadOnlyList<string> filePaths,
        string? localDeviceId = null,
        CancellationToken ct = default) =>
        SendFilesInternalAsync(peerIp, peerPort, filePaths, localDeviceId, relayToPhone: false, ct);

    public static Task<(bool Success, int FilesSent, string? Error)> SendRelayFilesToPhoneAsync(
        string peerIp,
        int peerPort,
        IReadOnlyList<string> filePaths,
        string? localDeviceId = null,
        CancellationToken ct = default) =>
        SendFilesInternalAsync(peerIp, peerPort, filePaths, localDeviceId, relayToPhone: true, ct);

    private static async Task<(bool Success, int FilesSent, string? Error)> SendFilesInternalAsync(
        string peerIp,
        int peerPort,
        IReadOnlyList<string> filePaths,
        string? localDeviceId,
        bool relayToPhone,
        CancellationToken ct)
    {
        if (NetworkHelper.IsLocalAddress(peerIp))
            return (false, 0, "Cannot send to this PC's own local IP address.");

        var existingFiles = filePaths.Where(File.Exists).ToList();
        if (existingFiles.Count == 0)
            return (false, 0, "No valid files to send.");

        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("X-Clip2PC-Device-Type", "pc");

        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(TimeSpan.FromSeconds(5));

        try
        {
            await ws.ConnectAsync(new Uri($"ws://{peerIp}:{peerPort}/"), connectCts.Token);
            await SendHelloAsync(ws, localDeviceId, ct);

            int sentCount = 0;
            byte[] buffer = ArrayPool<byte>.Shared.Rent(ChunkSize);
            try
            {
                foreach (string filePath in existingFiles)
                {
                    var fi = new FileInfo(filePath);
                    string transferId = Guid.NewGuid().ToString("N");
                    ClipPacket meta = relayToPhone
                        ? ClipPacket.CreateFileMeta(
                            fi.Name,
                            fi.Length,
                            GuessMimeType(fi.Name),
                            id: transferId,
                            relayTarget: "phone",
                            originId: localDeviceId,
                            hop: 0)
                        : ClipPacket.CreateFileMeta(
                            fi.Name,
                            fi.Length,
                            GuessMimeType(fi.Name),
                            id: transferId);

                    byte[] metaBytes = Encoding.UTF8.GetBytes(meta.ToJson());

                    await ws.SendAsync(metaBytes, WebSocketMessageType.Text, endOfMessage: true, ct);

                    await using var fs = new FileStream(
                        filePath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite,
                        ChunkSize,
                        useAsync: true);

                    if (fi.Length == 0)
                    {
                        await ws.SendAsync(ReadOnlyMemory<byte>.Empty, WebSocketMessageType.Binary, endOfMessage: true, ct);
                    }
                    else
                    {
                        long remaining = fi.Length;
                        while (remaining > 0)
                        {
                            int toRead = (int)Math.Min(ChunkSize, remaining);
                            int read = await fs.ReadAsync(buffer.AsMemory(0, toRead), ct);
                            if (read == 0)
                                break;

                            remaining -= read;
                            bool isLast = remaining == 0;
                            await ws.SendAsync(
                                new ReadOnlyMemory<byte>(buffer, 0, read),
                                WebSocketMessageType.Binary,
                                endOfMessage: isLast,
                                ct);
                        }
                    }

                    if (relayToPhone)
                    {
                        var (ackOk, ackError) = await WaitForRelayAckAsync(ws, transferId, ct);
                        if (!ackOk)
                            return (false, sentCount, ackError ?? "Relay to phone failed.");
                    }

                    sentCount++;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            try
            {
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
            }
            catch
            {
                // Ignore close handshake race
            }

            return (true, sentCount, null);
        }
        catch (Exception ex)
        {
            return (false, 0, ex.Message);
        }
    }

    private static async Task<(bool Ok, string? Error)> WaitForRelayAckAsync(
        ClientWebSocket ws,
        string transferId,
        CancellationToken ct)
    {
        byte[] recvBuffer = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            waitCts.CancelAfter(TimeSpan.FromSeconds(30));
            using var ms = new MemoryStream();

            while (!waitCts.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                ms.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(new ArraySegment<byte>(recvBuffer), waitCts.Token);
                    if (result.MessageType == WebSocketMessageType.Close)
                        return (false, "Relay connection closed before confirmation.");

                    if (ms.Length + result.Count <= 256 * 1024)
                        ms.Write(recvBuffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                if (result.MessageType != WebSocketMessageType.Text)
                    continue;

                string json = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                ClipPacket? pkt = ClipPacket.TryParse(json);
                if (pkt is null)
                    continue;

                if (pkt.Type.Equals("ping", StringComparison.OrdinalIgnoreCase))
                {
                    byte[] pongBytes = Encoding.UTF8.GetBytes(ClipPacket.CreatePong(pkt.Id).ToJson());
                    await ws.SendAsync(pongBytes, WebSocketMessageType.Text, endOfMessage: true, waitCts.Token);
                    continue;
                }

                if (pkt.Type.Equals("pc_hello_ack", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (pkt.Type.Equals("relay_ack", StringComparison.OrdinalIgnoreCase) &&
                    (string.IsNullOrWhiteSpace(pkt.Id) || pkt.Id.Equals(transferId, StringComparison.Ordinal)))
                {
                    return (true, null);
                }

                if (pkt.Type.Equals("relay_error", StringComparison.OrdinalIgnoreCase) &&
                    (string.IsNullOrWhiteSpace(pkt.Id) || pkt.Id.Equals(transferId, StringComparison.Ordinal)))
                {
                    return (false, string.IsNullOrWhiteSpace(pkt.Text) ? "Relay failed on peer PC." : pkt.Text);
                }
            }

            return (false, "Timed out waiting for relay confirmation.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(recvBuffer);
        }
    }

    public static async Task<(bool Success, string? Error)> SendTextAsync(
        string peerIp,
        int peerPort,
        string text,
        string? localDeviceId = null,
        CancellationToken ct = default)
    {
        if (NetworkHelper.IsLocalAddress(peerIp))
            return (false, "Cannot send to this PC's own local IP address.");

        if (string.IsNullOrEmpty(text))
            return (false, "Text is empty.");

        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("X-Clip2PC-Device-Type", "pc");

        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(TimeSpan.FromSeconds(5));

        try
        {
            await ws.ConnectAsync(new Uri($"ws://{peerIp}:{peerPort}/"), connectCts.Token);
            await SendHelloAsync(ws, localDeviceId, ct);

            byte[] textBytes = Encoding.UTF8.GetBytes(ClipPacket.CreateText(text).ToJson());
            await ws.SendAsync(textBytes, WebSocketMessageType.Text, endOfMessage: true, ct);

            try
            {
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
            }
            catch
            {
                // Ignore close race
            }

            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static async Task SendHelloAsync(ClientWebSocket ws, string? localDeviceId, CancellationToken ct)
    {
        var hello = new ClipPacket
        {
            Type = "pc_hello",
            Id = Guid.NewGuid().ToString("N"),
            OriginId = localDeviceId,
            DeviceName = Environment.MachineName,
            Text = NetworkHelper.GetPrimaryLocalIp(),
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };
        byte[] bytes = Encoding.UTF8.GetBytes(hello.ToJson());
        await ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct);
    }

    private static string GuessMimeType(string fileName)
    {
        return Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            ".pdf" => "application/pdf",
            ".txt" or ".log" or ".md" => "text/plain",
            ".json" => "application/json",
            ".zip" => "application/zip",
            ".mp4" => "video/mp4",
            ".mp3" => "audio/mpeg",
            ".apk" => "application/vnd.android.package-archive",
            _ => "application/octet-stream"
        };
    }
}
