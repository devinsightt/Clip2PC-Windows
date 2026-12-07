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
        public SemaphoreSlim SendLock { get; } = new(1, 1);

        // Cached incoming file_meta state for the next Binary message
        public string? PendingFileName { get; set; }
        public long? PendingByteSize { get; set; }

        public void Dispose()
        {
            Socket.Dispose();
            SendLock.Dispose();
        }
    }

    private readonly ConcurrentDictionary<Guid, ClientSession> _clients = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;

    public bool IsListening { get; private set; }
    public string? LastError { get; private set; }
    public int ConnectedCount => _clients.Count;

    public event Action<string, string>? TextReceived;
    public event Action<byte[], string>? ImageReceived;
    public event Action<string, string, long>? FileReceived;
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
            _listener = new TcpListener(IPAddress.Any, Port);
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
            ServerError?.Invoke($"WebSocket server failed on port {Port}: {ex.Message}");
        }
    }

    public Task SendClipAsync(string text) => BroadcastTextAsync(text);

    public async Task BroadcastTextAsync(string text)
    {
        if (_clients.IsEmpty)
            return;

        string json = ClipPacket.CreateText(text).ToJson();
        await BroadcastJsonAsync(json);
    }

    public async Task BroadcastJsonAsync(string serializedPacketJson)
    {
        if (_clients.IsEmpty || string.IsNullOrEmpty(serializedPacketJson))
            return;

        byte[] payload = Encoding.UTF8.GetBytes(serializedPacketJson);
        await BroadcastPayloadAsync(payload, WebSocketMessageType.Text);
    }

    public async Task BroadcastImageAsync(byte[] pngBytes)
    {
        if (_clients.IsEmpty || pngBytes.Length == 0)
            return;

        await BroadcastPayloadAsync(pngBytes, WebSocketMessageType.Binary);
    }

    /// <summary>
    /// Sends a file_meta ClipPacket followed immediately (under the same per-client SendLock)
    /// by the raw file bytes as a single WebSocket Binary message.
    /// </summary>
    public async Task<(bool Sent, string FileName, long ByteSize)> SendFileAsync(string filePath)
    {
        var fileInfo = new FileInfo(filePath);
        if (!fileInfo.Exists)
            throw new FileNotFoundException("File not found.", filePath);

        string fileName = fileInfo.Name;
        long byteSize = fileInfo.Length;

        if (_clients.IsEmpty)
            return (false, fileName, byteSize);

        string metaJson = ClipPacket.CreateFileMeta(fileName, byteSize, GuessMimeType(fileName)).ToJson();
        byte[] metaBytes = Encoding.UTF8.GetBytes(metaJson);

        bool anySent = false;
        var tasks = new List<Task<bool>>(_clients.Count);
        foreach (ClientSession client in _clients.Values)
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

    private async Task BroadcastPayloadAsync(byte[] payload, WebSocketMessageType messageType)
    {
        var tasks = new List<Task>(_clients.Count);
        foreach (ClientSession client in _clients.Values)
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

                string? secWebSocketKey = await PerformUpgradeHandshakeAsync(stream, handshakeCts.Token);
                if (secWebSocketKey is null)
                    return;

                using WebSocket ws = WebSocket.CreateFromStream(
                    stream,
                    isServer: true,
                    subProtocol: null,
                    keepAliveInterval: TimeSpan.FromSeconds(25));

                session = new ClientSession
                {
                    RemoteEndpoint = remoteIp,
                    Socket = ws
                };

                _clients[session.Id] = session;
                ClientCountChanged?.Invoke(_clients.Count);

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
                RemoveClient(session.Id);
        }
    }

    private static async Task<string?> PerformUpgradeHandshakeAsync(NetworkStream stream, CancellationToken ct)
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
            return wsKey;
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

    private async Task ReceivePendingFileAsync(
        ClientSession session,
        byte[] buffer,
        WebSocketReceiveResult firstResult,
        CancellationToken ct)
    {
        string fileName = SanitizeFileName(session.PendingFileName);
        long? expectedSize = session.PendingByteSize;
        session.PendingFileName = null;
        session.PendingByteSize = null;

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
                        return;
                }

                if (!writeFailed)
                    await fs.FlushAsync(ct);
            }

            if (!writeFailed)
                FileReceived?.Invoke(savedFileName, targetPath, expectedSize ?? totalWritten);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not WebSocketException and not IOException)
        {
            ServerError?.Invoke($"File receive error ({savedFileName}): {ex.Message}");
        }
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

        if (packet.Type.Equals("file_meta", StringComparison.OrdinalIgnoreCase))
        {
            session.PendingFileName = SanitizeFileName(packet.FileName);
            session.PendingByteSize = packet.ByteSize;
            return;
        }

        if (packet.Type.Equals("text", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrEmpty(packet.Text))
        {
            string incomingText = packet.Text;
            ApplyIncomingTextToClipboardAndUi(incomingText);
            TextReceived?.Invoke(incomingText, session.RemoteEndpoint);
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
        if (_clients.TryRemove(id, out ClientSession? removed))
        {
            removed.Dispose();
            ClientCountChanged?.Invoke(_clients.Count);
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        try { _listener?.Stop(); } catch { }
        _listener = null;
        IsListening = false;

        foreach (Guid id in _clients.Keys.ToArray())
            RemoveClient(id);

        _cts?.Dispose();
        _cts = null;
    }
}
