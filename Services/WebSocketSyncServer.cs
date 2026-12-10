using System.Buffers;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Clip2PC.Models;

namespace Clip2PC.Services;

/// <summary>
/// Lightweight RFC 6455 WebSocket server on port 8888 using TcpListener +
/// .NET 8 WebSocket.CreateFromStream (requires zero admin / URLACL permissions).
/// </summary>
public sealed class WebSocketSyncServer : IDisposable
{
    public const int Port = 8888;
    public int ListenPort { get; }

    public WebSocketSyncServer(int port = Port)
    {
        ListenPort = port > 0 ? port : Port;
    }
    private const string WebSocketMagicGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    private const int MaxHandshakeHeaderBytes = 8192;
    private const int MaxPayloadBytes = 20 * 1024 * 1024; // 20 MB for in-memory clipboard images
    private const long MaxFileBytes = 512L * 1024 * 1024; // 512 MB safety cap for streamed files
    private const int FileChunkSize = 64 * 1024;
    private const int MaxClipboardRetries = 5;
    private const int ClipboardRetryDelayMs = 40;

    private sealed class ClientSession : IDisposable
    {
        public Guid Id { get; } = Guid.NewGuid();
        public required string RemoteEndpoint { get; init; }
        public required WebSocket Socket { get; init; }
        public bool IsPcClient { get; init; }
        public string? PeerDeviceId { get; set; }
        public string? PeerHostName { get; set; }
        public SemaphoreSlim SendLock { get; } = new(1, 1);

        // Cached incoming file_meta or clip_img_meta state for the next Binary message
        public ClipPacket? PendingFileMeta { get; set; }
        public string? PendingFileName { get; set; }
        public long? PendingByteSize { get; set; }
        public ClipPacket? PendingClipImageMeta { get; set; }

        public void Dispose()
        {
            Socket.Dispose();
            SendLock.Dispose();
        }
    }

    private readonly ConcurrentDictionary<Guid, ClientSession> _phoneClients = new();
    private readonly ConcurrentDictionary<Guid, ClientSession> _peerPcClients = new();
    private readonly SemaphoreSlim _phoneAdmitLock = new(1, 1);
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;

    public string LocalDeviceId { get; set; } = string.Empty;
    public volatile bool AcceptPhoneConnections = true;
    public volatile bool AcceptPeerPcConnections = true;
    public volatile bool SinglePhoneMode = true;
    public Func<int>? ExternalPhoneCountProvider { get; set; }
    public bool IsListening { get; private set; }
    public string? LastError { get; private set; }

    public int PhoneLinkedCount => _phoneClients.Values.Count(c => c.Socket.State == WebSocketState.Open);
    public int PeerPcLinkedCount => _peerPcClients.Values.Count(c => c.Socket.State == WebSocketState.Open);
    public int ConnectedPhoneCount => PhoneLinkedCount;
    public int ConnectedCount => PhoneLinkedCount + PeerPcLinkedCount;

    public event Action<string, string>? TextReceived;
    public event Action<ClipPacket, string, bool>? RemoteTextPacketReceived;
    public event Action<byte[], string>? ImageReceived;
    public event Action<byte[], string, bool, ClipPacket?>? RemoteImageReceived;
    public event Action<string, string, long, bool>? FileReceived;
    public event Action<string, long>? FileRelayedToPhone;
    public event Action<string>? PhoneConnectionRejected;
    public event Action<string, string, int, string?>? PcPeerAnnounced;
    public event Action<int>? ClientCountChanged;
    public event Action<string>? ServerError;

    public static string GetReceivedFilesDirectory() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads",
            "Clip2PC");

    public void Start()
    {
        if (_listener is not null)
            return;

        try
        {
            _cts = new CancellationTokenSource();
            _listener = new TcpListener(IPAddress.Any, ListenPort);
            _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _listener.Start();
            IsListening = true;
            LastError = null;
            _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
        }
        catch (Exception ex)
        {
            try { _listener?.Stop(); } catch { }
            _listener = null;
            _cts?.Dispose();
            _cts = null;
            IsListening = false;
            LastError = ex.Message;
            ServerError?.Invoke($"WebSocket server failed on port {ListenPort}: {ex.Message}");
        }
    }

    public Task SendClipAsync(string text) => BroadcastTextAsync(text);

    public async Task BroadcastTextAsync(string text)
    {
        if (_phoneClients.IsEmpty)
            return;

        await BroadcastTextToPhonesAsync(text);
    }

    public async Task BroadcastJsonAsync(string serializedPacketJson)
    {
        if (_phoneClients.IsEmpty || string.IsNullOrEmpty(serializedPacketJson))
            return;

        byte[] payload = Encoding.UTF8.GetBytes(serializedPacketJson);
        await BroadcastPayloadToPhonesAsync(payload, WebSocketMessageType.Text);
    }

    public async Task BroadcastImageAsync(byte[] pngBytes)
    {
        if (_phoneClients.IsEmpty || pngBytes.Length == 0)
            return;

        await BroadcastPayloadToPhonesAsync(pngBytes, WebSocketMessageType.Binary);
    }

    public bool HasConnectedPhoneClient() => PhoneLinkedCount > 0;

    public bool HasConnectedPcSession(string peerIp, string? peerDeviceId = null) =>
        _peerPcClients.Values.Any(c =>
            c.Socket.State == WebSocketState.Open &&
            (c.RemoteEndpoint.Equals(peerIp, StringComparison.Ordinal) ||
             (!string.IsNullOrWhiteSpace(peerDeviceId) &&
              string.Equals(c.PeerDeviceId, peerDeviceId, StringComparison.Ordinal))));

    public IReadOnlyList<(string HostName, string IpAddress, string? DeviceId)> GetConnectedInboundPeerPcs() =>
        _peerPcClients.Values
            .Where(c => c.Socket.State == WebSocketState.Open)
            .Select(c => (string.IsNullOrWhiteSpace(c.PeerHostName) ? c.RemoteEndpoint : c.PeerHostName!, c.RemoteEndpoint, c.PeerDeviceId))
            .ToList();

    public Task DisconnectAllPhoneClientsAsync() =>
        DisconnectPoolAsync(_phoneClients, "Phone connection disabled");

    public Task DisconnectAllPeerPcClientsAsync() =>
        DisconnectPoolAsync(_peerPcClients, "Peer PC connection disabled");

    private async Task DisconnectPoolAsync(ConcurrentDictionary<Guid, ClientSession> pool, string reason)
    {
        foreach (Guid id in pool.Keys.ToArray())
        {
            if (pool.TryGetValue(id, out ClientSession? session))
            {
                try
                {
                    if (session.Socket.State == WebSocketState.Open ||
                        session.Socket.State == WebSocketState.CloseReceived)
                    {
                        using var closeCts = new CancellationTokenSource(300);
                        await session.Socket.CloseOutputAsync(
                            WebSocketCloseStatus.NormalClosure,
                            reason,
                            closeCts.Token);
                    }
                }
                catch
                {
                    // Force abort/dispose below
                }
                try { session.Socket.Abort(); } catch { }
                RemoveClient(session);
            }
        }
    }

    public async Task<int> BroadcastTextToPhonesAsync(string text)
    {
        if (!AcceptPhoneConnections || _phoneClients.IsEmpty || string.IsNullOrEmpty(text))
            return 0;

        // Omit PC relay metadata so Android ClipPacket.kt compatibility stays untouched
        string json = ClipPacket.CreateText(text).ToJson();
        byte[] payload = Encoding.UTF8.GetBytes(json);

        var tasks = new List<Task>();
        foreach (ClientSession client in _phoneClients.Values)
        {
            if (client.Socket.State == WebSocketState.Open)
                tasks.Add(SendToClientAsync(client, payload, WebSocketMessageType.Text));
        }

        if (tasks.Count > 0)
            await Task.WhenAll(tasks);

        return tasks.Count;
    }

    public async Task<int> BroadcastImageToPhonesAsync(byte[] pngBytes)
    {
        if (!AcceptPhoneConnections || _phoneClients.IsEmpty || pngBytes.Length == 0)
            return 0;

        var tasks = new List<Task>();
        foreach (ClientSession client in _phoneClients.Values)
        {
            if (client.Socket.State == WebSocketState.Open)
                tasks.Add(SendToClientAsync(client, pngBytes, WebSocketMessageType.Binary));
        }

        if (tasks.Count > 0)
            await Task.WhenAll(tasks);

        return tasks.Count;
    }

    public async Task<int> SendClipboardTextToPcSessionsAsync(
        ClipPacket packet,
        string? onlyPeerIp = null,
        IReadOnlySet<string>? alreadySentPeerKeys = null)
    {
        if (!AcceptPeerPcConnections || _peerPcClients.IsEmpty)
            return 0;

        byte[] payload = Encoding.UTF8.GetBytes(packet.ToJson());
        var seenInBatch = new HashSet<string>(StringComparer.Ordinal);
        var tasks = new List<Task>();

        foreach (ClientSession client in _peerPcClients.Values)
        {
            if (client.Socket.State != WebSocketState.Open)
                continue;

            if (!string.IsNullOrWhiteSpace(onlyPeerIp) &&
                !client.RemoteEndpoint.Equals(onlyPeerIp, StringComparison.Ordinal))
                continue;

            string peerKey = !string.IsNullOrWhiteSpace(client.PeerDeviceId)
                ? $"id:{client.PeerDeviceId}"
                : $"ip:{client.RemoteEndpoint}";

            if (alreadySentPeerKeys is not null &&
                (alreadySentPeerKeys.Contains(peerKey) || alreadySentPeerKeys.Contains($"ip:{client.RemoteEndpoint}")))
                continue;

            if (!seenInBatch.Add(peerKey))
                continue;

            tasks.Add(SendToClientAsync(client, payload, WebSocketMessageType.Text));
        }

        if (tasks.Count > 0)
            await Task.WhenAll(tasks);

        return tasks.Count;
    }

    public async Task<int> SendClipboardImageToPcSessionsAsync(
        byte[] pngBytes,
        string msgId,
        string originId,
        int hop,
        string? onlyPeerIp = null,
        IReadOnlySet<string>? alreadySentPeerKeys = null)
    {
        if (!AcceptPeerPcConnections || _peerPcClients.IsEmpty || pngBytes.Length == 0)
            return 0;

        byte[] metaBytes = Encoding.UTF8.GetBytes(
            ClipPacket.CreateClipImageMeta(msgId, originId, hop, pngBytes.Length).ToJson());

        var seenInBatch = new HashSet<string>(StringComparer.Ordinal);
        var tasks = new List<Task>();

        foreach (ClientSession client in _peerPcClients.Values)
        {
            if (client.Socket.State != WebSocketState.Open)
                continue;

            if (!string.IsNullOrWhiteSpace(onlyPeerIp) &&
                !client.RemoteEndpoint.Equals(onlyPeerIp, StringComparison.Ordinal))
                continue;

            string peerKey = !string.IsNullOrWhiteSpace(client.PeerDeviceId)
                ? $"id:{client.PeerDeviceId}"
                : $"ip:{client.RemoteEndpoint}";

            if (alreadySentPeerKeys is not null &&
                (alreadySentPeerKeys.Contains(peerKey) || alreadySentPeerKeys.Contains($"ip:{client.RemoteEndpoint}")))
                continue;

            if (!seenInBatch.Add(peerKey))
                continue;

            tasks.Add(SendMetaAndBinaryAsync(client, metaBytes, pngBytes));
        }

        if (tasks.Count > 0)
            await Task.WhenAll(tasks);

        return tasks.Count;
    }

    private async Task SendMetaAndBinaryAsync(ClientSession client, byte[] metaBytes, byte[] binaryPayload)
    {
        try
        {
            await client.SendLock.WaitAsync();
            try
            {
                if (client.Socket.State != WebSocketState.Open)
                    return;

                await client.Socket.SendAsync(new ReadOnlyMemory<byte>(metaBytes), WebSocketMessageType.Text, true, CancellationToken.None);
                await client.Socket.SendAsync(new ReadOnlyMemory<byte>(binaryPayload), WebSocketMessageType.Binary, true, CancellationToken.None);
            }
            finally
            {
                client.SendLock.Release();
            }
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException)
        {
            RemoveClient(client.Id);
        }
        catch (Exception ex)
        {
            ServerError?.Invoke($"WS image send error ({client.RemoteEndpoint}): {ex.Message}");
        }
    }

    /// <summary>
    /// Sends a file_meta ClipPacket followed immediately (under the same per-client SendLock)
    /// by the raw file bytes as a single WebSocket Binary message.
    /// </summary>
    public async Task<(bool Sent, string FileName, long ByteSize)> SendFileAsync(
        string filePath,
        string? overrideFileName = null)
    {
        var fileInfo = new FileInfo(filePath);
        if (!fileInfo.Exists)
            throw new FileNotFoundException("File not found.", filePath);

        string fileName = string.IsNullOrWhiteSpace(overrideFileName) ? fileInfo.Name : SanitizeFileName(overrideFileName);
        long byteSize = fileInfo.Length;

        if (!AcceptPhoneConnections || _phoneClients.IsEmpty)
            return (false, fileName, byteSize);

        string metaJson = ClipPacket.CreateFileMeta(fileName, byteSize, GuessMimeType(fileName)).ToJson();
        byte[] metaBytes = Encoding.UTF8.GetBytes(metaJson);

        bool anySent = false;
        var tasks = new List<Task<bool>>(_phoneClients.Count);
        foreach (ClientSession client in _phoneClients.Values)
        {
            if (client.Socket.State == WebSocketState.Open)
                tasks.Add(SendFileToClientAsync(client, filePath, metaBytes, byteSize));
        }

        if (tasks.Count > 0)
        {
            bool[] results = await Task.WhenAll(tasks);
            anySent = results.Any(r => r);
        }

        return (anySent, fileName, byteSize);
    }

    private async Task<bool> SendFileToClientAsync(
        ClientSession client,
        string filePath,
        byte[] metaBytes,
        long totalBytes)
    {
        byte[] chunkBuffer = ArrayPool<byte>.Shared.Rent(FileChunkSize);
        try
        {
            await client.SendLock.WaitAsync();
            try
            {
                if (client.Socket.State != WebSocketState.Open)
                    return false;

                // 1) Send file_meta text packet
                await client.Socket.SendAsync(
                    new ReadOnlyMemory<byte>(metaBytes),
                    WebSocketMessageType.Text,
                    endOfMessage: true,
                    CancellationToken.None);

                // 2) Stream raw binary payload under the same SendLock so no frame interleaves
                await using var fs = new FileStream(
                    filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite,
                    FileChunkSize,
                    useAsync: true);

                if (totalBytes == 0)
                {
                    await client.Socket.SendAsync(
                        ReadOnlyMemory<byte>.Empty,
                        WebSocketMessageType.Binary,
                        endOfMessage: true,
                        CancellationToken.None);
                    return true;
                }

                long remaining = totalBytes;
                while (remaining > 0)
                {
                    int toRead = (int)Math.Min(FileChunkSize, remaining);
                    int read = await fs.ReadAsync(chunkBuffer.AsMemory(0, toRead), CancellationToken.None);
                    if (read == 0)
                        break;

                    remaining -= read;
                    bool isLast = remaining == 0;

                    await client.Socket.SendAsync(
                        new ReadOnlyMemory<byte>(chunkBuffer, 0, read),
                        WebSocketMessageType.Binary,
                        endOfMessage: isLast,
                        CancellationToken.None);
                }

                return true;
            }
            finally
            {
                client.SendLock.Release();
            }
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException)
        {
            RemoveClient(client.Id);
            return false;
        }
        catch (Exception ex)
        {
            ServerError?.Invoke($"WS file send error ({client.RemoteEndpoint}): {ex.Message}");
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunkBuffer);
        }
    }

    private async Task BroadcastPayloadToPhonesAsync(byte[] payload, WebSocketMessageType messageType)
    {
        var tasks = new List<Task>(_phoneClients.Count);
        foreach (ClientSession client in _phoneClients.Values)
        {
            if (client.Socket.State == WebSocketState.Open)
                tasks.Add(SendToClientAsync(client, payload, messageType));
        }

        if (tasks.Count > 0)
            await Task.WhenAll(tasks);
    }

    private async Task SendToClientAsync(ClientSession client, byte[] payload, WebSocketMessageType messageType)
    {
        try
        {
            await client.SendLock.WaitAsync();
            try
            {
                if (client.Socket.State != WebSocketState.Open)
                    return;

                await client.Socket.SendAsync(
                    new ReadOnlyMemory<byte>(payload),
                    messageType,
                    endOfMessage: true,
                    CancellationToken.None);
            }
            finally
            {
                client.SendLock.Release();
            }
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException)
        {
            RemoveClient(client.Id);
        }
        catch (Exception ex)
        {
            ServerError?.Invoke($"WS send error ({client.RemoteEndpoint}): {ex.Message}");
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is not null)
        {
            try
            {
                TcpClient tcpClient = await _listener.AcceptTcpClientAsync(ct);
                tcpClient.NoDelay = true;
                _ = Task.Run(() => HandleClientAsync(tcpClient, ct), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                ServerError?.Invoke($"WS accept error: {ex.Message}");
                await Task.Delay(200, ct);
            }
        }
    }

    private async Task HandleClientAsync(TcpClient tcpClient, CancellationToken serverCt)
    {
        string remoteIp = (tcpClient.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "unknown";
        ClientSession? session = null;

        try
        {
            using (tcpClient)
            {
                NetworkStream stream = tcpClient.GetStream();
                using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
                handshakeCts.CancelAfter(TimeSpan.FromSeconds(5));

                var handshake = await PerformUpgradeHandshakeAsync(stream, handshakeCts.Token);
                if (handshake is null)
                    return;

                using WebSocket ws = WebSocket.CreateFromStream(
                    stream,
                    isServer: true,
                    subProtocol: null,
                    keepAliveInterval: TimeSpan.FromSeconds(25));

                session = new ClientSession
                {
                    RemoteEndpoint = remoteIp,
                    Socket = ws,
                    IsPcClient = handshake.Value.IsPcClient
                };

                if (!session.IsPcClient)
                {
                    if (!await TryAdmitPhoneSessionAsync(session, serverCt))
                        return;
                }
                else
                {
                    if (!AcceptPeerPcConnections)
                    {
                        using var rejectCts = new CancellationTokenSource(300);
                        await ws.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "Peer PC sync disabled", rejectCts.Token);
                        return;
                    }

                    _peerPcClients[session.Id] = session;
                    ClientCountChanged?.Invoke(ConnectedCount);
                }

                await ReceiveLoopAsync(session, serverCt);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
        catch (WebSocketException)
        {
            // Client disconnected abruptly
        }
        catch (IOException)
        {
            // Socket closed
        }
        catch (Exception ex)
        {
            ServerError?.Invoke($"WS client error ({remoteIp}): {ex.Message}");
        }
        finally
        {
            if (session is not null)
                RemoveClient(session);
        }
    }

    private static async Task<(string Key, bool IsPcClient)?> PerformUpgradeHandshakeAsync(NetworkStream stream, CancellationToken ct)
    {
        byte[] headerBuffer = ArrayPool<byte>.Shared.Rent(MaxHandshakeHeaderBytes);
        try
        {
            int totalRead = 0;
            int headerEndIndex = -1;

            while (totalRead < MaxHandshakeHeaderBytes)
            {
                int read = await stream.ReadAsync(headerBuffer.AsMemory(totalRead, MaxHandshakeHeaderBytes - totalRead), ct);
                if (read == 0)
                    return null;

                totalRead += read;
                headerEndIndex = IndexOfHeaderTerminator(headerBuffer.AsSpan(0, totalRead));
                if (headerEndIndex >= 0)
                    break;
            }

            if (headerEndIndex < 0)
                return null;

            string requestText = Encoding.ASCII.GetString(headerBuffer, 0, headerEndIndex);
            string[] lines = requestText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0 || !lines[0].StartsWith("GET ", StringComparison.OrdinalIgnoreCase))
                return null;

            string? wsKey = null;
            bool hasUpgrade = false;
            bool hasConnectionUpgrade = false;
            bool isPcClient = false;

            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon <= 0) continue;

                string name = lines[i][..colon].Trim();
                string value = lines[i][(colon + 1)..].Trim();

                if (name.Equals("Sec-WebSocket-Key", StringComparison.OrdinalIgnoreCase))
                    wsKey = value;
                else if (name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase) &&
                         value.Contains("websocket", StringComparison.OrdinalIgnoreCase))
                    hasUpgrade = true;
                else if (name.Equals("Connection", StringComparison.OrdinalIgnoreCase) &&
                         value.Contains("upgrade", StringComparison.OrdinalIgnoreCase))
                    hasConnectionUpgrade = true;
                else if (name.Equals("X-Clip2PC-Device-Type", StringComparison.OrdinalIgnoreCase) &&
                         value.Equals("pc", StringComparison.OrdinalIgnoreCase))
                    isPcClient = true;
            }

            if (string.IsNullOrEmpty(wsKey) || !hasUpgrade || !hasConnectionUpgrade)
            {
                byte[] badResp = Encoding.ASCII.GetBytes("HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(badResp, ct);
                return null;
            }

            string acceptKey = Convert.ToBase64String(
                SHA1.HashData(Encoding.ASCII.GetBytes(wsKey + WebSocketMagicGuid)));

            string response =
                "HTTP/1.1 101 Switching Protocols\r\n" +
                "Upgrade: websocket\r\n" +
                "Connection: Upgrade\r\n" +
                $"Sec-WebSocket-Accept: {acceptKey}\r\n\r\n";

            await stream.WriteAsync(Encoding.ASCII.GetBytes(response), ct);
            await stream.FlushAsync(ct);
            return (wsKey, isPcClient);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(headerBuffer);
        }
    }

    private static int IndexOfHeaderTerminator(ReadOnlySpan<byte> span)
    {
        for (int i = 0; i <= span.Length - 4; i++)
        {
            if (span[i] == '\r' && span[i + 1] == '\n' && span[i + 2] == '\r' && span[i + 3] == '\n')
                return i + 4;
        }
        return -1;
    }

    private async Task ReceiveLoopAsync(ClientSession session, CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(FileChunkSize);
        try
        {
            using var messageStream = new MemoryStream();

            while (!ct.IsCancellationRequested && session.Socket.State == WebSocketState.Open)
            {
                messageStream.SetLength(0);
                WebSocketReceiveResult result = await session.Socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    if (session.Socket.State == WebSocketState.CloseReceived)
                    {
                        await session.Socket.CloseOutputAsync(
                            WebSocketCloseStatus.NormalClosure,
                            "Closing",
                            CancellationToken.None);
                    }
                    return;
                }

                // Stream incoming binary file directly to disk if preceded by a file_meta packet
                if (result.MessageType == WebSocketMessageType.Binary &&
                    !string.IsNullOrEmpty(session.PendingFileName))
                {
                    await ReceivePendingFileAsync(session, buffer, result, ct);
                    continue;
                }

                // Otherwise buffer Text / Image frames in memory (up to 20 MB)
                bool oversized = false;
                if (result.Count > MaxPayloadBytes)
                {
                    oversized = true;
                }
                else
                {
                    messageStream.Write(buffer, 0, result.Count);
                }

                while (!result.EndOfMessage)
                {
                    result = await session.Socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);

                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        if (session.Socket.State == WebSocketState.CloseReceived)
                        {
                            await session.Socket.CloseOutputAsync(
                                WebSocketCloseStatus.NormalClosure,
                                "Closing",
                                CancellationToken.None);
                        }
                        return;
                    }

                    if (!oversized)
                    {
                        if (messageStream.Length + result.Count > MaxPayloadBytes)
                            oversized = true;
                        else
                            messageStream.Write(buffer, 0, result.Count);
                    }
                }

                if (oversized)
                {
                    ServerError?.Invoke($"Ignored oversized frame from {session.RemoteEndpoint} (>20 MB without file_meta).");
                    continue;
                }

                // Persistent try-catch so JSON errors, unknown packet types, or clipboard locks
                // NEVER abort or close an active WebSocket connection.
                try
                {
                    if (result.MessageType == WebSocketMessageType.Text)
                    {
                        string json = Encoding.UTF8.GetString(messageStream.GetBuffer(), 0, (int)messageStream.Length);
                        await ProcessIncomingTextFrameAsync(session, json);
                    }
                    else if (result.MessageType == WebSocketMessageType.Binary && messageStream.Length > 0)
                    {
                        byte[] imageBytes = messageStream.ToArray();
                        ClipPacket? imgMeta = session.PendingClipImageMeta;
                        session.PendingClipImageMeta = null;

                        if (RemoteImageReceived is not null)
                            RemoteImageReceived.Invoke(imageBytes, session.RemoteEndpoint, session.IsPcClient, imgMeta);
                        else
                            ImageReceived?.Invoke(imageBytes, session.RemoteEndpoint);
                    }
                }
                catch (Exception ex)
                {
                    ServerError?.Invoke($"WS message handling error ({session.RemoteEndpoint}): {ex.Message}");
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private Task ReceivePendingFileAsync(
        ClientSession session,
        byte[] buffer,
        WebSocketReceiveResult firstResult,
        CancellationToken ct) =>
        ReceiveAndHandleFileInternalAsync(session, buffer, firstResult, ct);

    private async Task<bool> TryAdmitPhoneSessionAsync(ClientSession session, CancellationToken ct)
    {
        List<ClientSession>? staleSameIpSessions = null;
        await _phoneAdmitLock.WaitAsync(ct);
        try
        {
            if (!AcceptPhoneConnections)
            {
                using var rejectCts = new CancellationTokenSource(300);
                await session.Socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "Phone sync disabled", rejectCts.Token);
                return false;
            }

            if (SinglePhoneMode)
            {
                // Safe same-phone reconnect: replace any existing WS session from the same remote IP
                foreach (ClientSession existing in _phoneClients.Values)
                {
                    if (existing.RemoteEndpoint.Equals(session.RemoteEndpoint, StringComparison.Ordinal))
                    {
                        staleSameIpSessions ??= [];
                        staleSameIpSessions.Add(existing);
                    }
                }

                if (staleSameIpSessions is not null)
                {
                    foreach (ClientSession stale in staleSameIpSessions)
                        _phoneClients.TryRemove(stale.Id, out _);
                }

                int otherActivePhones =
                    _phoneClients.Values.Count(c => c.Socket.State == WebSocketState.Open) +
                    (ExternalPhoneCountProvider?.Invoke() ?? 0);

                if (otherActivePhones > 0)
                {
                    using var rejectCts = new CancellationTokenSource(300);
                    await session.Socket.CloseOutputAsync(
                        WebSocketCloseStatus.PolicyViolation,
                        "Single Phone Mode active",
                        rejectCts.Token);
                    PhoneConnectionRejected?.Invoke(
                        $"Blocked extra Phone ({session.RemoteEndpoint}): Single Phone Mode active");
                    return false;
                }
            }

            _phoneClients[session.Id] = session;
        }
        finally
        {
            _phoneAdmitLock.Release();
        }

        if (staleSameIpSessions is not null)
        {
            foreach (ClientSession stale in staleSameIpSessions)
            {
                try
                {
                    if (stale.Socket.State == WebSocketState.Open || stale.Socket.State == WebSocketState.CloseReceived)
                    {
                        using var closeCts = new CancellationTokenSource(250);
                        await stale.Socket.CloseOutputAsync(
                            WebSocketCloseStatus.NormalClosure,
                            "Replaced by same-phone reconnect",
                            closeCts.Token);
                    }
                }
                catch
                {
                    // Ignore close race on stale socket
                }
                try { stale.Socket.Abort(); } catch { }
            }
        }

        ClientCountChanged?.Invoke(ConnectedCount);
        return true;
    }

    private async Task<bool> ReceiveAndHandleFileInternalAsync(
        ClientSession session,
        byte[] buffer,
        WebSocketReceiveResult firstResult,
        CancellationToken ct)
    {
        ClipPacket? pendingMeta = session.PendingFileMeta;
        string fileName = SanitizeFileName(session.PendingFileName ?? pendingMeta?.FileName);
        long? expectedSize = session.PendingByteSize ?? pendingMeta?.ByteSize;
        session.PendingFileMeta = null;
        session.PendingFileName = null;
        session.PendingByteSize = null;

        bool isPhoneRelay = session.IsPcClient &&
                            pendingMeta?.RelayTarget is not null &&
                            pendingMeta.RelayTarget.Equals("phone", StringComparison.OrdinalIgnoreCase);

        if (isPhoneRelay)
        {
            await HandlePhoneFileRelayAsync(session, pendingMeta!, fileName, expectedSize, buffer, firstResult, ct);
            return true;
        }

        string targetDir = GetReceivedFilesDirectory();
        Directory.CreateDirectory(targetDir);
        string targetPath = GetUniqueFilePath(targetDir, fileName);
        string savedFileName = Path.GetFileName(targetPath);
        long totalWritten = 0;

        try
        {
            bool writeFailed = false;

            await using (var fs = new FileStream(
                targetPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                FileChunkSize,
                useAsync: true))
            {
                WebSocketReceiveResult current = firstResult;

                while (true)
                {
                    if (current.Count > 0 && !writeFailed)
                    {
                        if (totalWritten + current.Count <= MaxFileBytes)
                        {
                            try
                            {
                                await fs.WriteAsync(buffer.AsMemory(0, current.Count), ct);
                                totalWritten += current.Count;
                            }
                            catch (IOException ex)
                            {
                                writeFailed = true;
                                ServerError?.Invoke($"File write error ({savedFileName}): {ex.Message}");
                            }
                        }
                    }

                    if (current.EndOfMessage)
                        break;

                    current = await session.Socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                    if (current.MessageType == WebSocketMessageType.Close)
                        return false;
                }

                if (!writeFailed)
                    await fs.FlushAsync(ct);
            }

            if (!writeFailed)
                FileReceived?.Invoke(savedFileName, targetPath, expectedSize ?? totalWritten, session.IsPcClient);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not WebSocketException and not IOException)
        {
            ServerError?.Invoke($"File receive error ({savedFileName}): {ex.Message}");
        }

        return true;
    }

    private async Task HandlePhoneFileRelayAsync(
        ClientSession session,
        ClipPacket pendingMeta,
        string fileName,
        long? expectedSize,
        byte[] buffer,
        WebSocketReceiveResult firstResult,
        CancellationToken ct)
    {
        if ((pendingMeta.Hop ?? 0) >= 1)
        {
            await DrainBinaryMessageAsync(session, buffer, firstResult, ct);
            await SendRelayErrorAsync(session, pendingMeta.Id, fileName, "Relay hop limit exceeded");
            return;
        }

        if (!AcceptPhoneConnections || PhoneLinkedCount == 0)
        {
            await DrainBinaryMessageAsync(session, buffer, firstResult, ct);
            await SendRelayErrorAsync(session, pendingMeta.Id, fileName, "No phone connected on relay PC");
            return;
        }

        // Stream incoming payload to an ephemeral temp file (never into Downloads\Clip2PC)
        string tempPath = Path.Combine(Path.GetTempPath(), $"clip2pc_relay_{Guid.NewGuid():N}.tmp");
        long totalWritten = 0;

        try
        {
            bool writeFailed = false;
            await using (var fs = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                FileChunkSize,
                useAsync: true))
            {
                WebSocketReceiveResult current = firstResult;
                while (true)
                {
                    if (current.Count > 0 && !writeFailed && totalWritten + current.Count <= MaxFileBytes)
                    {
                        try
                        {
                            await fs.WriteAsync(buffer.AsMemory(0, current.Count), ct);
                            totalWritten += current.Count;
                        }
                        catch (IOException)
                        {
                            writeFailed = true;
                        }
                    }

                    if (current.EndOfMessage)
                        break;

                    current = await session.Socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                    if (current.MessageType == WebSocketMessageType.Close)
                        return;
                }

                if (!writeFailed)
                    await fs.FlushAsync(ct);
            }

            if (writeFailed)
            {
                await SendRelayErrorAsync(session, pendingMeta.Id, fileName, "Relay staging write error");
                return;
            }

            var (sent, _, byteSize) = await SendFileAsync(tempPath, overrideFileName: fileName);
            if (!sent)
            {
                await SendRelayErrorAsync(session, pendingMeta.Id, fileName, "No phone connected on relay PC");
                return;
            }

            byte[] ackBytes = Encoding.UTF8.GetBytes(
                ClipPacket.CreateRelayAck(pendingMeta.Id, fileName, expectedSize ?? byteSize).ToJson());
            await SendToClientAsync(session, ackBytes, WebSocketMessageType.Text);
            FileRelayedToPhone?.Invoke(fileName, expectedSize ?? byteSize);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not WebSocketException and not IOException)
        {
            await SendRelayErrorAsync(session, pendingMeta.Id, fileName, ex.Message);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch
            {
                // Ignore temp cleanup race
            }
        }
    }

    private static async Task DrainBinaryMessageAsync(
        ClientSession session,
        byte[] buffer,
        WebSocketReceiveResult firstResult,
        CancellationToken ct)
    {
        WebSocketReceiveResult current = firstResult;
        while (!current.EndOfMessage)
        {
            current = await session.Socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
            if (current.MessageType == WebSocketMessageType.Close)
                break;
        }
    }

    private Task SendRelayErrorAsync(ClientSession session, string? id, string fileName, string error)
    {
        byte[] errBytes = Encoding.UTF8.GetBytes(
            ClipPacket.CreateRelayError(id, fileName, error).ToJson());
        return SendToClientAsync(session, errBytes, WebSocketMessageType.Text);
    }

    private async Task ProcessIncomingTextFrameAsync(ClientSession session, string json)
    {
        ClipPacket? packet = ClipPacket.TryParse(json);
        if (packet is null)
            return;

        if (packet.Type.Equals("ping", StringComparison.OrdinalIgnoreCase))
        {
            byte[] pongPayload = Encoding.UTF8.GetBytes(ClipPacket.CreatePong(packet.Id).ToJson());
            await SendToClientAsync(session, pongPayload, WebSocketMessageType.Text);
            return;
        }

        if (packet.Type.Equals("pc_hello", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(packet.OriginId) &&
                !string.IsNullOrWhiteSpace(LocalDeviceId) &&
                string.Equals(packet.OriginId, LocalDeviceId, StringComparison.Ordinal))
            {
                // Self-connection rejected cleanly
                await session.Socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "Self peer rejected", CancellationToken.None);
                return;
            }

            string peerIp = !string.IsNullOrWhiteSpace(packet.Text) && IPAddress.TryParse(packet.Text, out _)
                ? packet.Text
                : session.RemoteEndpoint;
            if ((NetworkHelper.IsLocalAddress(peerIp) && !NetworkHelper.IsLocalAddress(session.RemoteEndpoint)) ||
                (NetworkHelper.IsSameSubnetAsLocal(session.RemoteEndpoint) && !NetworkHelper.IsSameSubnetAsLocal(peerIp)))
            {
                peerIp = session.RemoteEndpoint;
            }

            string peerHost = string.IsNullOrWhiteSpace(packet.DeviceName) ? peerIp : packet.DeviceName;
            session.PeerDeviceId = packet.OriginId;
            session.PeerHostName = peerHost;

            PcPeerAnnounced?.Invoke(peerHost, peerIp, ListenPort, packet.OriginId);

            var ack = new ClipPacket
            {
                Type = "pc_hello_ack",
                Id = packet.Id,
                OriginId = string.IsNullOrWhiteSpace(LocalDeviceId) ? null : LocalDeviceId,
                DeviceName = Environment.MachineName,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };
            byte[] ackBytes = Encoding.UTF8.GetBytes(ack.ToJson());
            await SendToClientAsync(session, ackBytes, WebSocketMessageType.Text);
            return;
        }

        if (packet.Type.Equals("file_meta", StringComparison.OrdinalIgnoreCase))
        {
            session.PendingFileMeta = packet;
            session.PendingFileName = SanitizeFileName(packet.FileName);
            session.PendingByteSize = packet.ByteSize;
            return;
        }

        if (packet.Type.Equals("clip_img_meta", StringComparison.OrdinalIgnoreCase))
        {
            session.PendingClipImageMeta = packet;
            return;
        }

        if (packet.Type.Equals("text", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrEmpty(packet.Text))
        {
            if (RemoteTextPacketReceived is not null)
            {
                RemoteTextPacketReceived.Invoke(packet, session.RemoteEndpoint, session.IsPcClient);
            }
            else
            {
                string incomingText = packet.Text;
                ApplyIncomingTextToClipboardAndUi(incomingText);
                TextReceived?.Invoke(incomingText, session.RemoteEndpoint);
            }
        }
    }

    private void ApplyIncomingTextToClipboardAndUi(string text)
    {
        var wpfApp = System.Windows.Application.Current;
        if (wpfApp is null)
            return;

        var app = wpfApp as App;
        app?.ClipboardWatcher?.MarkTextSuppressed(text);

        _ = wpfApp.Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                for (int attempt = 0; attempt < MaxClipboardRetries; attempt++)
                {
                    try
                    {
                        app?.ClipboardWatcher?.SetWritingFlag(true);
                        try
                        {
                            System.Windows.Clipboard.SetText(text);
                            app?.ClipboardWatcher?.UpdateLastProgrammaticSequence();
                        }
                        finally
                        {
                            app?.ClipboardWatcher?.SetWritingFlag(false);
                        }
                        break;
                    }
                    catch (COMException)
                    {
                        await Task.Delay(ClipboardRetryDelayMs);
                    }
                }

                app?.AddIncomingTextHistory(text, "WS");
            }
            catch (Exception ex)
            {
                ServerError?.Invoke($"Clipboard UI apply error: {ex.Message}");
            }
        });
    }

    private static string SanitizeFileName(string? rawName)
    {
        string baseName = Path.GetFileName(rawName ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(baseName))
            return $"clip2pc_{DateTime.Now:yyyyMMdd_HHmmss}.bin";

        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(baseName.Length);
        foreach (char c in baseName)
            sb.Append(invalid.Contains(c) ? '_' : c);

        string cleaned = sb.ToString().Trim();
        return string.IsNullOrEmpty(cleaned) || cleaned is "." or ".."
            ? $"clip2pc_{DateTime.Now:yyyyMMdd_HHmmss}.bin"
            : cleaned;
    }

    public static string GetUniqueFilePath(string directory, string fileName)
    {
        string candidate = Path.Combine(directory, fileName);
        if (!File.Exists(candidate))
            return candidate;

        string stem = Path.GetFileNameWithoutExtension(fileName);
        string ext = Path.GetExtension(fileName);

        for (int index = 1; index < 10000; index++)
        {
            string numbered = Path.Combine(directory, $"{stem} ({index}){ext}");
            if (!File.Exists(numbered))
                return numbered;
        }

        return Path.Combine(directory, $"{stem}_{Guid.NewGuid():N}{ext}");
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

    private void RemoveClient(Guid id)
    {
        if (_phoneClients.TryRemove(id, out ClientSession? phoneRemoved))
        {
            phoneRemoved.Dispose();
            ClientCountChanged?.Invoke(ConnectedCount);
            return;
        }

        if (_peerPcClients.TryRemove(id, out ClientSession? pcRemoved))
        {
            pcRemoved.Dispose();
            ClientCountChanged?.Invoke(ConnectedCount);
        }
    }

    private void RemoveClient(ClientSession session) => RemoveClient(session.Id);

    public void Dispose()
    {
        _cts?.Cancel();
        try { _listener?.Stop(); } catch { }
        _listener = null;
        IsListening = false;

        foreach (Guid id in _phoneClients.Keys.ToArray())
            RemoveClient(id);

        foreach (Guid id in _peerPcClients.Keys.ToArray())
            RemoveClient(id);

        _cts?.Dispose();
        _cts = null;
        _phoneAdmitLock.Dispose();
    }
}
