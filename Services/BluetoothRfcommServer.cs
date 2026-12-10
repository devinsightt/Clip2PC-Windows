using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using Clip2PC.Models;

namespace Clip2PC.Services;

public enum BluetoothServerStatus
{
    Unavailable,
    Listening,
    Connected,
    Error
}

/// <summary>
/// Native Win32 Winsock2 (AF_BTH / BTHPROTO_RFCOMM) Serial Port Profile (SPP) server
/// for offline clipboard text sync with Android over Bluetooth.
/// </summary>
public sealed class BluetoothRfcommServer : IDisposable
{
    private static readonly Guid SppServiceUuid = new("00001101-0000-1000-8000-00805F9B34FB");

    private const int AF_BTH = 32;
    private const int SOCK_STREAM = 1;
    private const int BTHPROTO_RFCOMM = 3;
    private const uint BT_PORT_ANY = 0xFFFFFFFF;
    private const int NS_BTH = 16;
    private const int RNRSERVICE_REGISTER = 0;
    private const int RNRSERVICE_DELETE = 2;
    private static readonly IntPtr InvalidSocket = new(-1);

    private readonly ConcurrentDictionary<IntPtr, object> _clientLocks = new();
    private readonly ConcurrentDictionary<IntPtr, ulong> _clientAddresses = new();
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private IntPtr _listenSocket = InvalidSocket;
    private bool _wsaInitialized;
    private bool _sdpRegistered;
    private SOCKADDR_BTH _boundAddr;

    public BluetoothServerStatus Status { get; private set; } = BluetoothServerStatus.Unavailable;
    public string StatusText { get; private set; } = "Initializing...";
    public int ConnectedCount => _clientLocks.Count;
    public bool IsEnabled { get; private set; } = true;
    public volatile bool SinglePhoneMode = true;
    public Func<int>? ExternalPhoneCountProvider { get; set; }

    public event Action<string, string>? TextReceived;
    public event Action<string>? ClientRejected;
    public event Action? StatusChanged;

    public void Start()
    {
        if (!IsEnabled || _acceptTask is not null)
            return;

        _cts = new CancellationTokenSource();
        _acceptTask = Task.Run(() => RunServerLoopAsync(_cts.Token));
    }

    public void SetEnabled(bool enabled)
    {
        if (IsEnabled == enabled)
            return;

        IsEnabled = enabled;
        if (!enabled)
        {
            StopInternal();
            SetStatus(BluetoothServerStatus.Unavailable, "Disabled");
        }
        else
        {
            Restart();
        }
    }

    public void Restart()
    {
        StopInternal();
        if (IsEnabled)
            Start();
    }

    public void SendText(string text)
    {
        if (_clientLocks.IsEmpty || string.IsNullOrEmpty(text))
            return;

        SendJson(ClipPacket.CreateText(text).ToJson());
    }

    public void SendJson(string serializedPacketJson)
    {
        if (_clientLocks.IsEmpty || string.IsNullOrEmpty(serializedPacketJson))
            return;

        string jsonLine = serializedPacketJson + "\n";
        byte[] bytes = Encoding.UTF8.GetBytes(jsonLine);

        foreach (var kvp in _clientLocks)
        {
            IntPtr clientSock = kvp.Key;
            object sendLock = kvp.Value;
            lock (sendLock)
            {
                int sent = 0;
                while (sent < bytes.Length)
                {
                    byte[] slice = sent == 0 ? bytes : bytes[sent..];
                    int n = send(clientSock, slice, slice.Length, 0);
                    if (n <= 0)
                    {
                        RemoveClient(clientSock);
                        break;
                    }
                    sent += n;
                }
            }
        }
    }

    private async Task RunServerLoopAsync(CancellationToken ct)
    {
        try
        {
            if (!IsBluetoothRadioAvailable())
            {
                SetStatus(BluetoothServerStatus.Unavailable, "Radio Off / None");
                return;
            }

            if (WSAStartup(0x0202, out _) != 0)
            {
                SetStatus(BluetoothServerStatus.Error, "WSAStartup failed");
                return;
            }
            _wsaInitialized = true;

            _listenSocket = socket(AF_BTH, SOCK_STREAM, BTHPROTO_RFCOMM);
            if (_listenSocket == InvalidSocket)
            {
                int err = WSAGetLastError();
                SetStatus(BluetoothServerStatus.Unavailable, $"Unavailable ({err})");
                return;
            }

            var addr = new SOCKADDR_BTH
            {
                AddressFamily = AF_BTH,
                BtAddr = 0,
                ServiceClassId = Guid.Empty,
                Port = BT_PORT_ANY
            };

            int addrSize = Marshal.SizeOf<SOCKADDR_BTH>();
            if (bind(_listenSocket, ref addr, addrSize) != 0)
            {
                int err = WSAGetLastError();
                SetStatus(BluetoothServerStatus.Error, $"Bind failed ({err})");
                return;
            }

            _boundAddr = addr;
            if (getsockname(_listenSocket, ref _boundAddr, ref addrSize) != 0)
            {
                int err = WSAGetLastError();
                SetStatus(BluetoothServerStatus.Error, $"getsockname failed ({err})");
                return;
            }

            if (!RegisterSdpService(_boundAddr, addrSize, register: true))
            {
                int err = WSAGetLastError();
                SetStatus(BluetoothServerStatus.Error, $"SDP reg failed ({err})");
                return;
            }
            _sdpRegistered = true;

            if (listen(_listenSocket, 4) != 0)
            {
                int err = WSAGetLastError();
                SetStatus(BluetoothServerStatus.Error, $"Listen failed ({err})");
                return;
            }

            SetStatus(BluetoothServerStatus.Listening, $"SPP Ch {_boundAddr.Port}");

            while (!ct.IsCancellationRequested)
            {
                var clientAddr = new SOCKADDR_BTH();
                int clientLen = Marshal.SizeOf<SOCKADDR_BTH>();
                IntPtr clientSock = accept(_listenSocket, ref clientAddr, ref clientLen);
                if (clientSock == InvalidSocket)
                {
                    if (ct.IsCancellationRequested)
                        break;
                    await Task.Delay(250, ct);
                    continue;
                }

                if (!IsEnabled)
                {
                    try { closesocket(clientSock); } catch { }
                    continue;
                }

                if (SinglePhoneMode)
                {
                    // Safe same-phone BT reconnect: replace stale socket from the same BT address
                    if (clientAddr.BtAddr != 0)
                    {
                        foreach (var kvp in _clientAddresses)
                        {
                            if (kvp.Value == clientAddr.BtAddr)
                                RemoveClient(kvp.Key);
                        }
                    }

                    int otherPhones = _clientLocks.Count + (ExternalPhoneCountProvider?.Invoke() ?? 0);
                    if (otherPhones > 0)
                    {
                        try { closesocket(clientSock); } catch { }
                        ClientRejected?.Invoke($"Blocked extra BT Phone ({FormatBtAddress(clientAddr.BtAddr)}): Single Phone Mode active");
                        continue;
                    }
                }

                _clientAddresses[clientSock] = clientAddr.BtAddr;
                _clientLocks[clientSock] = new object();
                UpdateConnectedStatus();
                _ = Task.Run(() => HandleClientReceive(clientSock, clientAddr.BtAddr, ct), ct);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
        catch (Exception ex)
        {
            SetStatus(BluetoothServerStatus.Error, ex.Message);
        }
    }

    private void HandleClientReceive(IntPtr clientSock, ulong btAddr, CancellationToken ct)
    {
        string deviceLabel = FormatBtAddress(btAddr);
        byte[] recvBuf = new byte[4096];
        var textAccumulator = new StringBuilder();

        try
        {
            while (!ct.IsCancellationRequested)
            {
                int received = recv(clientSock, recvBuf, recvBuf.Length, 0);
                if (received <= 0)
                    break;

                string chunk = Encoding.UTF8.GetString(recvBuf, 0, received);
                textAccumulator.Append(chunk);

                DrainBufferedPackets(textAccumulator, deviceLabel);
            }
        }
        catch
        {
            // Client disconnected
        }
        finally
        {
            RemoveClient(clientSock);
        }
    }

    private void DrainBufferedPackets(StringBuilder sb, string deviceLabel)
    {
        while (sb.Length > 0)
        {
            string current = sb.ToString();

            // 1) Newline-delimited JSON packet
            int nlIndex = current.IndexOf('\n');
            if (nlIndex >= 0)
            {
                string line = current[..nlIndex].Trim();
                sb.Remove(0, nlIndex + 1);
                TryEmitPacket(line, deviceLabel);
                continue;
            }

            // 2) Single-object JSON without trailing newline
            int firstBrace = current.IndexOf('{');
            if (firstBrace > 0)
            {
                sb.Remove(0, firstBrace);
                continue;
            }

            if (firstBrace == 0)
            {
                int endIdx = FindBalancedJsonEnd(current);
                if (endIdx >= 0)
                {
                    string jsonObj = current[..(endIdx + 1)];
                    sb.Remove(0, endIdx + 1);
                    TryEmitPacket(jsonObj, deviceLabel);
                    continue;
                }
            }

            // Wait for more bytes (guard against unbounded garbage)
            if (sb.Length > 512 * 1024)
                sb.Clear();
            break;
        }
    }

    private void TryEmitPacket(string raw, string deviceLabel)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return;

        ClipPacket? packet = ClipPacket.TryParse(raw);
        if (packet is not null &&
            packet.Type.Equals("text", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrEmpty(packet.Text))
        {
            TextReceived?.Invoke(packet.Text, $"BT {deviceLabel}");
        }
    }

    private static int FindBalancedJsonEnd(string text)
    {
        int depth = 0;
        bool inString = false;
        bool escaped = false;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (escaped)
            {
                escaped = false;
                continue;
            }
            if (c == '\\' && inString)
            {
                escaped = true;
                continue;
            }
            if (c == '"')
            {
                inString = !inString;
                continue;
            }
            if (inString)
                continue;

            if (c == '{') depth++;
            else if (c == '}')
            {
                depth--;
                if (depth == 0)
                    return i;
            }
        }
        return -1;
    }

    private void RemoveClient(IntPtr clientSock)
    {
        _clientAddresses.TryRemove(clientSock, out _);
        if (_clientLocks.TryRemove(clientSock, out _))
        {
            try { closesocket(clientSock); } catch { }
            UpdateConnectedStatus();
        }
    }

    private void UpdateConnectedStatus()
    {
        int count = _clientLocks.Count;
        if (count > 0)
            SetStatus(BluetoothServerStatus.Connected, $"{count} BT Connected");
        else if (_listenSocket != InvalidSocket)
            SetStatus(BluetoothServerStatus.Listening, $"SPP Ch {_boundAddr.Port}");
    }

    private void SetStatus(BluetoothServerStatus status, string text)
    {
        Status = status;
        StatusText = text;
        StatusChanged?.Invoke();
    }

    private static bool IsBluetoothRadioAvailable()
    {
        try
        {
            var findParams = new BLUETOOTH_FIND_RADIO_PARAMS
            {
                dwSize = Marshal.SizeOf<BLUETOOTH_FIND_RADIO_PARAMS>()
            };
            IntPtr hFind = BluetoothFindFirstRadio(ref findParams, out IntPtr hRadio);
            if (hFind == IntPtr.Zero)
                return false;

            if (hRadio != IntPtr.Zero)
                CloseHandle(hRadio);
            BluetoothFindRadioClose(hFind);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool RegisterSdpService(SOCKADDR_BTH boundAddr, int addrSize, bool register)
    {
        IntPtr addrPtr = Marshal.AllocHGlobal(addrSize);
        IntPtr csAddrPtr = Marshal.AllocHGlobal(Marshal.SizeOf<CSADDR_INFO>());
        IntPtr guidPtr = Marshal.AllocHGlobal(Marshal.SizeOf<Guid>());
        IntPtr namePtr = Marshal.StringToHGlobalUni("Clip2PC");
        IntPtr commentPtr = Marshal.StringToHGlobalUni("Clip2PC Fast Clipboard Sync SPP");

        try
        {
            Marshal.StructureToPtr(boundAddr, addrPtr, false);
            Marshal.StructureToPtr(SppServiceUuid, guidPtr, false);

            var csAddr = new CSADDR_INFO
            {
                LocalAddr = new SOCKET_ADDRESS { lpSockaddr = addrPtr, iSockaddrLength = addrSize },
                RemoteAddr = new SOCKET_ADDRESS { lpSockaddr = IntPtr.Zero, iSockaddrLength = 0 },
                iSocketType = SOCK_STREAM,
                iProtocol = BTHPROTO_RFCOMM
            };
            Marshal.StructureToPtr(csAddr, csAddrPtr, false);

            var querySet = new WSAQUERYSETW
            {
                dwSize = Marshal.SizeOf<WSAQUERYSETW>(),
                lpszServiceInstanceName = namePtr,
                lpServiceClassId = guidPtr,
                lpszComment = commentPtr,
                dwNameSpace = NS_BTH,
                dwNumberOfCsAddrs = 1,
                lpcsaBuffer = csAddrPtr
            };

            int op = register ? RNRSERVICE_REGISTER : RNRSERVICE_DELETE;
            return WSASetServiceW(ref querySet, op, 0) == 0;
        }
        finally
        {
            Marshal.FreeHGlobal(addrPtr);
            Marshal.FreeHGlobal(csAddrPtr);
            Marshal.FreeHGlobal(guidPtr);
            Marshal.FreeHGlobal(namePtr);
            Marshal.FreeHGlobal(commentPtr);
        }
    }

    private static string FormatBtAddress(ulong addr)
    {
        byte[] b = BitConverter.GetBytes(addr);
        return $"{b[5]:X2}:{b[4]:X2}:{b[3]:X2}:{b[2]:X2}:{b[1]:X2}:{b[0]:X2}";
    }

    private void StopInternal()
    {
        _cts?.Cancel();

        foreach (IntPtr sock in _clientLocks.Keys.ToArray())
            RemoveClient(sock);

        if (_sdpRegistered)
        {
            try { RegisterSdpService(_boundAddr, Marshal.SizeOf<SOCKADDR_BTH>(), register: false); } catch { }
            _sdpRegistered = false;
        }

        if (_listenSocket != InvalidSocket)
        {
            try { closesocket(_listenSocket); } catch { }
            _listenSocket = InvalidSocket;
        }

        _cts?.Dispose();
        _cts = null;
        _acceptTask = null;

        if (_wsaInitialized)
        {
            try { WSACleanup(); } catch { }
            _wsaInitialized = false;
        }
    }

    public void Dispose()
    {
        StopInternal();
    }

    #region Native Win32 Interop

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct SOCKADDR_BTH
    {
        public ushort AddressFamily;
        public ulong BtAddr;
        public Guid ServiceClassId;
        public uint Port;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SOCKET_ADDRESS
    {
        public IntPtr lpSockaddr;
        public int iSockaddrLength;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CSADDR_INFO
    {
        public SOCKET_ADDRESS LocalAddr;
        public SOCKET_ADDRESS RemoteAddr;
        public int iSocketType;
        public int iProtocol;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WSAQUERYSETW
    {
        public int dwSize;
        public IntPtr lpszServiceInstanceName;
        public IntPtr lpServiceClassId;
        public IntPtr lpVersion;
        public IntPtr lpszComment;
        public int dwNameSpace;
        public IntPtr lpNSProviderId;
        public IntPtr lpszContext;
        public int dwNumberOfProtocols;
        public IntPtr lpafpProtocols;
        public IntPtr lpszQueryString;
        public int dwNumberOfCsAddrs;
        public IntPtr lpcsaBuffer;
        public int dwOutputFlags;
        public IntPtr lpBlob;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WSAData
    {
        public ushort wVersion;
        public ushort wHighVersion;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 404)]
        public byte[] Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BLUETOOTH_FIND_RADIO_PARAMS
    {
        public int dwSize;
    }

    [DllImport("ws2_32.dll", SetLastError = true)]
    private static extern int WSAStartup(ushort wVersionRequested, out WSAData lpWSAData);

    [DllImport("ws2_32.dll")]
    private static extern int WSACleanup();

    [DllImport("ws2_32.dll")]
    private static extern int WSAGetLastError();

    [DllImport("ws2_32.dll", SetLastError = true)]
    private static extern IntPtr socket(int af, int type, int protocol);

    [DllImport("ws2_32.dll", SetLastError = true)]
    private static extern int bind(IntPtr s, ref SOCKADDR_BTH addr, int addrlen);

    [DllImport("ws2_32.dll", SetLastError = true)]
    private static extern int getsockname(IntPtr s, ref SOCKADDR_BTH addr, ref int addrlen);

    [DllImport("ws2_32.dll", SetLastError = true)]
    private static extern int listen(IntPtr s, int backlog);

    [DllImport("ws2_32.dll", SetLastError = true)]
    private static extern IntPtr accept(IntPtr s, ref SOCKADDR_BTH addr, ref int addrlen);

    [DllImport("ws2_32.dll", SetLastError = true)]
    private static extern int recv(IntPtr s, byte[] buf, int len, int flags);

    [DllImport("ws2_32.dll", SetLastError = true)]
    private static extern int send(IntPtr s, byte[] buf, int len, int flags);

    [DllImport("ws2_32.dll")]
    private static extern int closesocket(IntPtr s);

    [DllImport("ws2_32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int WSASetServiceW(ref WSAQUERYSETW lpqsRegInfo, int essoperation, int dwControlFlags);

    [DllImport("bthprops.cpl", SetLastError = true)]
    private static extern IntPtr BluetoothFindFirstRadio(ref BLUETOOTH_FIND_RADIO_PARAMS pbtfrp, out IntPtr phRadio);

    [DllImport("bthprops.cpl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BluetoothFindRadioClose(IntPtr hFind);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    #endregion
}
