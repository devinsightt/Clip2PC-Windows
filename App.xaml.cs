using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Windows;
using Clip2PC.Models;
using Clip2PC.Services;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace Clip2PC;

public partial class App : System.Windows.Application
{
    private const string SingleInstanceMutexName = @"Local\Clip2PC_SingleInstance_Mutex";
    private const string IpcPipeName = "Clip2PC_IPC_Pipe";
    private const int MaxHistoryItems = 12;

    private sealed class IpcShareRequest
    {
        public string Target { get; set; } = "phone"; // "phone" | "pc"
        public List<string> Files { get; set; } = [];
        public string? Text { get; set; }
    }

    private Mutex? _instanceMutex;
    private CancellationTokenSource? _ipcCts;

    private WinForms.NotifyIcon? _trayIcon;
    private Drawing.Icon? _appDrawingIcon;
    private WinForms.ToolStripMenuItem? _pauseMenuItem;
    private WinForms.ToolStripMenuItem? _resumeMenuItem;
    private WinForms.ToolStripMenuItem? _trayStatusMenuItem;

    private readonly ClipboardDeduplicator _deduplicator = new();
    private ClipboardWatcher? _clipboardWatcher;
    private WebSocketSyncServer? _wsServer;
    private UdpDiscoveryBroadcaster? _udpBroadcaster;
    private BluetoothRfcommServer? _btServer;
    private PcPeerDiscoveryService? _pcDiscovery;
    private PcPeerSyncSession? _pcSyncSession;

    private AppSettingsData _settings = new();
    private string? _selectedPeerIp;

    private MainWindow? _popupWindow;
    private DateTime _lastPopupDeactivatedUtc = DateTime.MinValue;
    private bool _hadPhoneClient;
    private bool _phoneConnectionDropped;
    private string? _lastBalloonFilePath;

    public ObservableCollection<SyncHistoryItem> RecentItems { get; } = [];
    public ClipboardDeduplicator Deduplicator => _deduplicator;
    public ClipboardWatcher? ClipboardWatcher => _clipboardWatcher;
    public WebSocketSyncServer? WsServer => _wsServer;
    public UdpDiscoveryBroadcaster? UdpBroadcaster => _udpBroadcaster;
    public BluetoothRfcommServer? BtServer => _btServer;
    public PcPeerDiscoveryService? PcDiscovery => _pcDiscovery;
    public PcPeerSyncSession? PcSyncSession => _pcSyncSession;

    public string DeviceId => _settings.DeviceId;
    public string? SelectedPeerIp => _selectedPeerIp;
    public string? ManualPeerEndpoint => _settings.ManualPeerEndpoint;

    public bool IsPhoneConnectionEnabled => _settings.IsPhoneConnectionEnabled;
    public bool IsSinglePhoneModeEnabled => _settings.IsSinglePhoneModeEnabled;
    public bool IsPeerPcConnectionEnabled => _settings.IsPeerPcConnectionEnabled;
    public bool IsPcClipboardSyncEnabled => _settings.IsPcClipboardSyncEnabled;
    public bool IsThreeWayRelayActive =>
        _settings.IsPhoneConnectionEnabled &&
        _settings.IsPeerPcConnectionEnabled &&
        _settings.IsPcClipboardSyncEnabled;

    public int PhoneLinkedCount =>
        _settings.IsPhoneConnectionEnabled
            ? (_wsServer?.PhoneLinkedCount ?? 0) + (_btServer?.ConnectedCount ?? 0)
            : 0;

    public int PeerPcLinkedCount
    {
        get
        {
            if (!_settings.IsPeerPcConnectionEnabled)
                return 0;

            var keys = new HashSet<string>(StringComparer.Ordinal);
            if (_pcSyncSession?.IsConnected == true && !string.IsNullOrWhiteSpace(_pcSyncSession.TargetIp))
            {
                keys.Add(!string.IsNullOrWhiteSpace(_pcSyncSession.ConnectedPeerDeviceId)
                    ? $"id:{_pcSyncSession.ConnectedPeerDeviceId}"
                    : $"ip:{_pcSyncSession.TargetIp}");
            }

            if (_wsServer is not null)
            {
                foreach (var (_, ip, devId) in _wsServer.GetConnectedInboundPeerPcs())
                {
                    keys.Add(!string.IsNullOrWhiteSpace(devId) ? $"id:{devId}" : $"ip:{ip}");
                }
            }

            return keys.Count;
        }
    }

    public bool IsAutoSyncPaused => _clipboardWatcher?.IsPaused ?? !_settings.IsAutoSyncEnabled;
    public bool IsAutoSyncEnabled => _settings.IsAutoSyncEnabled;
    public bool IsConnectionDropped =>
        (_settings.IsPhoneConnectionEnabled && _phoneConnectionDropped) ||
        !(_wsServer?.IsListening ?? false);

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var (cliFiles, cliRoute) = ParseCliShareArgs(e.Args);
        bool startMinimized = IsMinimizedArgPresent(e.Args);
        ShareActivationPayload? sharePayload = await WinRtShareTargetService.TryExtractShareTargetAsync();

        _instanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            if (sharePayload is not null)
            {
                string routeName = sharePayload.Route == ShareTargetRoute.Pc ? "pc" : "phone";
                WinRtShareTargetService.LogBreadcrumb(
                    $"Forwarding ShareTarget payload to active instance (route={routeName}, files={sharePayload.FilePaths.Count}, hasText={!string.IsNullOrEmpty(sharePayload.Text)}).");

                var req = new IpcShareRequest
                {
                    Target = routeName,
                    Files = sharePayload.FilePaths.ToList(),
                    Text = sharePayload.Text
                };
                await SendIpcMessageToActiveInstanceAsync($"IPC_JSON|{JsonSerializer.Serialize(req)}");
                WinRtShareTargetService.LogBreadcrumb("ShareTarget IPC handoff complete; exiting helper instance.");
            }
            else if (cliFiles.Count > 0)
            {
                var req = new IpcShareRequest
                {
                    Target = cliRoute == ShareTargetRoute.Pc ? "pc" : "phone",
                    Files = cliFiles
                };
                await SendIpcMessageToActiveInstanceAsync($"IPC_JSON|{JsonSerializer.Serialize(req)}");
            }
            else if (!startMinimized)
            {
                await SendIpcMessageToActiveInstanceAsync("SHOW_POPUP");
            }

            Shutdown(0);
            return;
        }

        // Load persisted settings FIRST before creating services, tray UI, or MainWindow
        _settings = AppSettingsService.Load();
        _selectedPeerIp = _settings.SelectedPeerIp;
        SessionEnding += (_, _) => FlushSettingsOnShutdown();

        SystemIntegrationService.RegisterShellIntegrations();

        _ipcCts = new CancellationTokenSource();
        StartIpcPipeServer(_ipcCts.Token);

        InitializeServices();
        InitializeTrayIcon();

        _popupWindow = new MainWindow(this);
        _popupWindow.Deactivated += (_, _) =>
        {
            _lastPopupDeactivatedUtc = DateTime.UtcNow;
            _popupWindow?.HidePopup();
        };

        RefreshUiState();

        if (sharePayload is not null)
        {
            _ = Dispatcher.InvokeAsync(() => HandleShareRequestWhenReadyAsync(new IpcShareRequest
            {
                Target = sharePayload.Route == ShareTargetRoute.Pc ? "pc" : "phone",
                Files = sharePayload.FilePaths.ToList(),
                Text = sharePayload.Text
            }));
            return;
        }

        if (cliFiles.Count > 0)
        {
            _ = Dispatcher.InvokeAsync(() => HandleShareRequestWhenReadyAsync(new IpcShareRequest
            {
                Target = cliRoute == ShareTargetRoute.Pc ? "pc" : "phone",
                Files = cliFiles
            }));
            return;
        }

        if (!startMinimized)
        {
            _lastBalloonFilePath = null;
            _trayIcon?.ShowBalloonTip(
                2200,
                "Clip2PC is running",
                $"Listening on {NetworkHelper.GetPrimaryLocalIp()}:{WebSocketSyncServer.Port}. Click the tray icon to pair.",
                WinForms.ToolTipIcon.Info);
        }
    }

    private static bool IsMinimizedArgPresent(string[] args) =>
        args.Any(a =>
            a.Equals("--minimized", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("-minimized", StringComparison.OrdinalIgnoreCase));

    private static (List<string> Files, ShareTargetRoute Route) ParseCliShareArgs(string[] args)
    {
        var files = new List<string>();
        ShareTargetRoute route = ShareTargetRoute.Phone;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg.Equals("--send-pc", StringComparison.OrdinalIgnoreCase))
            {
                route = ShareTargetRoute.Pc;
                continue;
            }

            if (arg.StartsWith("--send-pc=", StringComparison.OrdinalIgnoreCase))
            {
                route = ShareTargetRoute.Pc;
                string path = arg["--send-pc=".Length..].Trim('"');
                if (File.Exists(path)) files.Add(path);
                continue;
            }

            if (arg.Equals("--send-file", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                string path = args[++i].Trim('"');
                if (File.Exists(path)) files.Add(path);
                continue;
            }

            if (arg.StartsWith("--send-file=", StringComparison.OrdinalIgnoreCase))
            {
                string path = arg["--send-file=".Length..].Trim('"');
                if (File.Exists(path)) files.Add(path);
                continue;
            }

            if (arg.StartsWith('-'))
                continue;

            string candidate = arg.Trim('"');
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                files.Add(candidate);
        }

        return (files, route);
    }

    private static async Task SendIpcMessageToActiveInstanceAsync(string message)
    {
        try
        {
            using var pipeClient = new NamedPipeClientStream(".", IpcPipeName, PipeDirection.Out, PipeOptions.Asynchronous);
            await pipeClient.ConnectAsync(2000);
            using var writer = new StreamWriter(pipeClient, Encoding.UTF8, leaveOpen: false) { AutoFlush = true };
            await writer.WriteLineAsync(message);
        }
        catch (Exception ex)
        {
            WinRtShareTargetService.LogBreadcrumb($"IPC send failed: {ex.Message}");
        }
    }

    private void StartIpcPipeServer(CancellationToken ct)
    {
        Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var pipeServer = new NamedPipeServerStream(
                        IpcPipeName,
                        PipeDirection.In,
                        NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);

                    await pipeServer.WaitForConnectionAsync(ct);

                    using var reader = new StreamReader(pipeServer, Encoding.UTF8);
                    string? line = await reader.ReadLineAsync(ct);
                    if (string.IsNullOrWhiteSpace(line))
                        continue;

                    if (line.Equals("SHOW_POPUP", StringComparison.Ordinal))
                    {
                        _ = Dispatcher.InvokeAsync(ShowOrFocusPopup);
                    }
                    else if (line.StartsWith("IPC_JSON|", StringComparison.Ordinal))
                    {
                        string json = line["IPC_JSON|".Length..];
                        IpcShareRequest? req = JsonSerializer.Deserialize<IpcShareRequest>(json);
                        if (req is not null)
                            _ = Dispatcher.InvokeAsync(() => DispatchShareRequestAsync(req));
                    }
                    else if (line.StartsWith("SEND_FILE|", StringComparison.Ordinal))
                    {
                        string filePath = line["SEND_FILE|".Length..];
                        _ = Dispatcher.InvokeAsync(() => SendFileToPhonesAsync(filePath));
                    }
                    else if (line.StartsWith("SEND_TEXT_B64|", StringComparison.Ordinal))
                    {
                        string b64 = line["SEND_TEXT_B64|".Length..];
                        string text = Encoding.UTF8.GetString(Convert.FromBase64String(b64));
                        _ = Dispatcher.InvokeAsync(() => SendClipAsync(text));
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    await Task.Delay(150, ct);
                }
            }
        }, ct);
    }

    private void InitializeServices()
    {
        _clipboardWatcher = new ClipboardWatcher(Dispatcher, _deduplicator);
        _wsServer = new WebSocketSyncServer
        {
            LocalDeviceId = _settings.DeviceId,
            AcceptPhoneConnections = _settings.IsPhoneConnectionEnabled,
            AcceptPeerPcConnections = _settings.IsPeerPcConnectionEnabled,
            SinglePhoneMode = _settings.IsSinglePhoneModeEnabled,
            ExternalPhoneCountProvider = () => _btServer?.ConnectedCount ?? 0
        };
        _udpBroadcaster = new UdpDiscoveryBroadcaster();
        _btServer = new BluetoothRfcommServer
        {
            SinglePhoneMode = _settings.IsSinglePhoneModeEnabled,
            ExternalPhoneCountProvider = () => _wsServer?.PhoneLinkedCount ?? 0
        };
        _pcDiscovery = new PcPeerDiscoveryService
        {
            LocalDeviceId = _settings.DeviceId,
            IsIpConnectedCheck = ip =>
                (_pcSyncSession?.IsConnected == true && string.Equals(_pcSyncSession.TargetIp, ip, StringComparison.Ordinal)) ||
                (_wsServer?.HasConnectedPcSession(ip) == true)
        };
        _pcSyncSession = new PcPeerSyncSession(
            _settings.DeviceId,
            peerIp => _wsServer?.HasConnectedPcSession(peerIp) ?? false);

        _clipboardWatcher.TextPacketCopied += OnLocalTextPacketCopied;
        _clipboardWatcher.ImageCopied += OnLocalImageCopied;

        _wsServer.RemoteTextPacketReceived += OnWebSocketRemoteTextReceived;
        _wsServer.RemoteImageReceived += OnWebSocketRemoteImageReceived;
        _wsServer.FileReceived += OnRemoteFileReceived;
        _wsServer.FileRelayedToPhone += OnFileRelayedToPhone;
        _wsServer.PhoneConnectionRejected += notice => Dispatcher.InvokeAsync(() => LogPhoneRejected(notice));
        _wsServer.PcPeerAnnounced += (host, ip, port, devId) =>
            _pcDiscovery?.RegisterOrUpdatePeer(host, ip, port, "Incoming", isManual: false, peerDeviceId: devId);
        _wsServer.ClientCountChanged += _ => Dispatcher.Invoke(OnClientCountChanged);

        _btServer.TextReceived += OnBluetoothTextReceived;
        _btServer.ClientRejected += notice => Dispatcher.InvokeAsync(() => LogPhoneRejected(notice));
        _btServer.StatusChanged += () => Dispatcher.Invoke(OnClientCountChanged);

        _pcDiscovery.PeersChanged += () => Dispatcher.Invoke(() =>
        {
            ConfigurePcSyncSession();
            RefreshUiState();
        });

        _pcSyncSession.TextPacketReceived += OnOutboundPcTextReceived;
        _pcSyncSession.ImageReceived += OnOutboundPcImageReceived;
        _pcSyncSession.PeerIdentified += (host, ip, port) =>
            _pcDiscovery?.RegisterOrUpdatePeer(host, ip, port, "Persistent", isManual: false, peerDeviceId: _pcSyncSession.ConnectedPeerDeviceId);
        _pcSyncSession.ConnectionStateChanged += () => Dispatcher.Invoke(RefreshUiState);

        _clipboardWatcher.IsPaused = !_settings.IsAutoSyncEnabled;
        _clipboardWatcher.Start();
        _wsServer.Start();

        if (_settings.IsPhoneConnectionEnabled)
        {
            _udpBroadcaster.Start();
            _btServer.Start();
        }
        else
        {
            _udpBroadcaster.SetEnabled(false);
            _btServer.SetEnabled(false);
        }

        if (_settings.IsPeerPcConnectionEnabled)
        {
            if (PeerPickerWindow.TryParseEndpoint(_settings.ManualPeerEndpoint, out string manualIp, out int manualPort))
                _pcDiscovery.RegisterOrUpdatePeer(manualIp, manualIp, manualPort, "Manual", isManual: true);

            _pcDiscovery.Start();
            ConfigurePcSyncSession();
        }
        else
        {
            _pcDiscovery.SetEnabled(false);
        }
    }

    private void InitializeTrayIcon()
    {
        _appDrawingIcon = LoadAppIcon();

        var menu = new WinForms.ContextMenuStrip();

        _trayStatusMenuItem = new WinForms.ToolStripMenuItem("Auto-Sync: Active")
        {
            Enabled = false
        };

        var openItem = new WinForms.ToolStripMenuItem("Open Clip2PC");
        openItem.Click += (_, _) => ShowOrFocusPopup();

        _resumeMenuItem = new WinForms.ToolStripMenuItem("Resume Auto-Sync")
        {
            Visible = false
        };
        _resumeMenuItem.Click += (_, _) => ResumeAutoSync();

        _pauseMenuItem = new WinForms.ToolStripMenuItem("Pause Auto-Sync");
        _pauseMenuItem.Click += (_, _) => TogglePauseSync();

        var openDownloadsItem = new WinForms.ToolStripMenuItem("Open Received Files Folder");
        openDownloadsItem.Click += (_, _) => OpenReceivedFilesFolder();

        var copyUrlItem = new WinForms.ToolStripMenuItem("Copy WS Endpoint URL");
        copyUrlItem.Click += (_, _) =>
        {
            string url = $"ws://{NetworkHelper.GetPrimaryLocalIp()}:{WebSocketSyncServer.Port}";
            _clipboardWatcher?.SetTextFromRemote(url);
        };

        var exitItem = new WinForms.ToolStripMenuItem("Quit Clip2PC");
        exitItem.Click += (_, _) => QuitApplication();

        menu.Items.Add(_trayStatusMenuItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(openItem);
        menu.Items.Add(_resumeMenuItem);
        menu.Items.Add(_pauseMenuItem);
        menu.Items.Add(openDownloadsItem);
        menu.Items.Add(copyUrlItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(exitItem);

        _trayIcon = new WinForms.NotifyIcon
        {
            Icon = _appDrawingIcon ?? Drawing.SystemIcons.Application,
            Text = "Clip2PC: Fast Clipboard Sync",
            ContextMenuStrip = menu,
            Visible = true
        };

        _trayIcon.MouseClick += (_, args) =>
        {
            if (args.Button == WinForms.MouseButtons.Left)
                TogglePopupFromTrayClick();
        };

        _trayIcon.BalloonTipClicked += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_lastBalloonFilePath))
                OpenFolderForFile(_lastBalloonFilePath);
        };
    }

    private static Drawing.Icon? LoadAppIcon()
    {
        try
        {
            var resourceInfo = GetResourceStream(new Uri("pack://application:,,,/app_icon.ico", UriKind.Absolute));
            if (resourceInfo?.Stream is not null)
                return new Drawing.Icon(resourceInfo.Stream);
        }
        catch
        {
            // Fall back to executable icon
        }

        string? exePath = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
            return Drawing.Icon.ExtractAssociatedIcon(exePath);

        return null;
    }

    private void TogglePopupFromTrayClick()
    {
        if (_popupWindow is null)
            return;

        if ((DateTime.UtcNow - _lastPopupDeactivatedUtc).TotalMilliseconds < 250)
            return;

        if (_popupWindow.IsVisible)
            _popupWindow.HidePopup();
        else
            ShowOrFocusPopup();
    }

    public void ShowOrFocusPopup()
    {
        if (_popupWindow is null)
            return;

        _popupWindow.ShowNearTaskbar();
        _popupWindow.RefreshStatus();
    }

    public void TogglePauseSync() => SetAutoSyncEnabled(!IsAutoSyncEnabled);

    public void SetAutoSyncEnabled(bool enabled)
    {
        _settings.IsAutoSyncEnabled = enabled;
        AppSettingsService.Save(_settings);

        if (_clipboardWatcher is null)
            return;

        if (enabled)
        {
            ResumeAutoSync();
            return;
        }

        _clipboardWatcher.IsPaused = true;
        RefreshUiState();
    }

    public void ResumeAutoSync()
    {
        _settings.IsAutoSyncEnabled = true;
        AppSettingsService.Save(_settings);

        if (_clipboardWatcher is null)
            return;

        _clipboardWatcher.IsPaused = false;
        _phoneConnectionDropped = false;

        if (_wsServer is not null && !_wsServer.IsListening)
            _wsServer.Start();

        if (_settings.IsPhoneConnectionEnabled)
        {
            if (_udpBroadcaster is not null && !_udpBroadcaster.IsRunning)
                _udpBroadcaster.Start();

            if (_btServer is not null &&
                (_btServer.Status == BluetoothServerStatus.Unavailable || _btServer.Status == BluetoothServerStatus.Error))
            {
                _btServer.Restart();
            }
        }

        ConfigurePcSyncSession();
        RefreshUiState();
    }

    public async void SetPhoneConnectionEnabled(bool enabled)
    {
        if (_settings.IsPhoneConnectionEnabled == enabled)
            return;

        _settings.IsPhoneConnectionEnabled = enabled;
        AppSettingsService.Save(_settings);

        if (_wsServer is not null)
            _wsServer.AcceptPhoneConnections = enabled;

        if (!enabled)
        {
            _phoneConnectionDropped = false;
            _hadPhoneClient = false;
            _btServer?.SetEnabled(false);
            _udpBroadcaster?.SetEnabled(false);
            if (_wsServer is not null)
                await _wsServer.DisconnectAllPhoneClientsAsync();
        }
        else
        {
            _udpBroadcaster?.SetEnabled(true);
            _btServer?.SetEnabled(true);
        }

        RefreshUiState();
    }

    public void SetSinglePhoneModeEnabled(bool enabled)
    {
        if (_settings.IsSinglePhoneModeEnabled == enabled)
            return;

        _settings.IsSinglePhoneModeEnabled = enabled;
        AppSettingsService.Save(_settings);

        if (_wsServer is not null)
            _wsServer.SinglePhoneMode = enabled;
        if (_btServer is not null)
            _btServer.SinglePhoneMode = enabled;

        RefreshUiState();
    }

    public async void SetPeerPcConnectionEnabled(bool enabled)
    {
        if (_settings.IsPeerPcConnectionEnabled == enabled)
            return;

        _settings.IsPeerPcConnectionEnabled = enabled;
        AppSettingsService.Save(_settings);

        if (_wsServer is not null)
            _wsServer.AcceptPeerPcConnections = enabled;

        if (!enabled)
        {
            _pcSyncSession?.Configure(null, WebSocketSyncServer.Port, enabled: false);
            _pcDiscovery?.SetEnabled(false);
            if (_wsServer is not null)
                await _wsServer.DisconnectAllPeerPcClientsAsync();
        }
        else
        {
            _pcDiscovery?.SetEnabled(true);
            if (PeerPickerWindow.TryParseEndpoint(_settings.ManualPeerEndpoint, out string manualIp, out int manualPort))
                _pcDiscovery?.RegisterOrUpdatePeer(manualIp, manualIp, manualPort, "Manual", isManual: true);
            ConfigurePcSyncSession();
        }

        RefreshUiState();
    }

    public void SetPcClipboardSyncEnabled(bool enabled)
    {
        if (_settings.IsPcClipboardSyncEnabled == enabled)
            return;

        _settings.IsPcClipboardSyncEnabled = enabled;
        AppSettingsService.Save(_settings);
        ConfigurePcSyncSession();
        RefreshUiState();
    }

    public void SelectPeer(string? ip)
    {
        if (!string.IsNullOrWhiteSpace(ip) && NetworkHelper.IsLocalAddress(ip))
            return;

        _selectedPeerIp = ip;
        _settings.SelectedPeerIp = ip;
        _settings.SelectedPeerDeviceId = string.IsNullOrWhiteSpace(ip)
            ? null
            : GetKnownPeersWithInbound()
                .FirstOrDefault(p => p.IpAddress.Equals(ip, StringComparison.Ordinal))
                ?.DeviceId;
        AppSettingsService.Save(_settings);
        ConfigurePcSyncSession();
        RefreshUiState();
    }

    public (bool Success, string? Error) SaveManualPeerEndpoint(string endpointText)
    {
        if (!PeerPickerWindow.TryParseEndpoint(endpointText, out string ip, out int port))
            return (false, "INVALID IP");

        if (NetworkHelper.IsLocalAddress(ip))
            return (false, "SELF IP BLOCKED");

        string normalized = $"{ip}:{port}";
        _settings.ManualPeerEndpoint = normalized;
        _settings.SelectedPeerIp = ip;
        _settings.SelectedPeerDeviceId = GetKnownPeersWithInbound()
            .FirstOrDefault(p => p.IpAddress.Equals(ip, StringComparison.Ordinal))
            ?.DeviceId;
        _selectedPeerIp = ip;
        AppSettingsService.Save(_settings);

        _pcDiscovery?.RegisterOrUpdatePeer(ip, ip, port, "Manual", isManual: true);
        ConfigurePcSyncSession();
        RefreshUiState();
        return (true, null);
    }

    private void ConfigurePcSyncSession()
    {
        if (_pcSyncSession is null)
            return;

        if (!_settings.IsPeerPcConnectionEnabled)
        {
            _pcSyncSession.Configure(null, WebSocketSyncServer.Port, enabled: false);
            return;
        }

        IReadOnlyList<PcPeerInfo> peers = GetKnownPeersWithInbound();
        PcPeerInfo? target = null;

        if (!string.IsNullOrWhiteSpace(_settings.SelectedPeerDeviceId))
        {
            target = peers.FirstOrDefault(p =>
                !string.IsNullOrWhiteSpace(p.DeviceId) &&
                p.DeviceId.Equals(_settings.SelectedPeerDeviceId, StringComparison.OrdinalIgnoreCase));
        }

        if (target is null && !string.IsNullOrWhiteSpace(_selectedPeerIp) && !NetworkHelper.IsLocalAddress(_selectedPeerIp))
            target = peers.FirstOrDefault(p => p.IpAddress.Equals(_selectedPeerIp, StringComparison.Ordinal));

        if (target is null && peers.Count == 1)
            target = peers[0];

        if (target is not null && !NetworkHelper.IsLocalAddress(target.IpAddress))
        {
            if (!string.Equals(_selectedPeerIp, target.IpAddress, StringComparison.Ordinal))
            {
                _selectedPeerIp = target.IpAddress;
                _settings.SelectedPeerIp = target.IpAddress;
                AppSettingsService.Save(_settings);
            }
            _pcSyncSession.Configure(target.IpAddress, target.Port, enabled: true);
        }
        else
        {
            _pcSyncSession.Configure(null, WebSocketSyncServer.Port, enabled: false);
        }
    }

    public IReadOnlyList<PcPeerInfo> GetKnownPeersWithInbound()
    {
        if (!_settings.IsPeerPcConnectionEnabled)
            return [];

        var byKey = new Dictionary<string, PcPeerInfo>(StringComparer.OrdinalIgnoreCase);

        void MergePeer(PcPeerInfo candidate)
        {
            if (NetworkHelper.IsLocalAddress(candidate.IpAddress) ||
                (!string.IsNullOrWhiteSpace(candidate.DeviceId) &&
                 string.Equals(candidate.DeviceId, _settings.DeviceId, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            string key = !string.IsNullOrWhiteSpace(candidate.DeviceId)
                ? $"id:{candidate.DeviceId.Trim().ToLowerInvariant()}"
                : $"ip:{candidate.IpAddress}";

            // Also match any existing entry sharing IP or DeviceId
            string? existingKey = byKey.ContainsKey(key)
                ? key
                : byKey.FirstOrDefault(kvp =>
                    kvp.Value.IpAddress.Equals(candidate.IpAddress, StringComparison.Ordinal) ||
                    (!string.IsNullOrWhiteSpace(candidate.DeviceId) &&
                     !string.IsNullOrWhiteSpace(kvp.Value.DeviceId) &&
                     kvp.Value.DeviceId.Equals(candidate.DeviceId, StringComparison.OrdinalIgnoreCase))).Key;

            if (existingKey is null)
            {
                byKey[key] = candidate;
                return;
            }

            PcPeerInfo existing = byKey[existingKey];
            bool existingSame = NetworkHelper.IsSameSubnetAsLocal(existing.IpAddress);
            bool candidateSame = NetworkHelper.IsSameSubnetAsLocal(candidate.IpAddress);

            if (!existingSame && candidateSame)
            {
                existing.IpAddress = candidate.IpAddress;
                existing.Port = candidate.Port;
            }

            if (string.IsNullOrWhiteSpace(existing.DeviceId) && !string.IsNullOrWhiteSpace(candidate.DeviceId))
                existing.DeviceId = candidate.DeviceId;

            if (candidate.IsManual)
                existing.IsManual = true;

            if (!existingKey.Equals(key, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(candidate.DeviceId))
            {
                byKey.Remove(existingKey);
                byKey[key] = existing;
            }
        }

        if (_pcDiscovery is not null)
        {
            foreach (PcPeerInfo p in _pcDiscovery.GetPeers())
                MergePeer(p);
        }

        if (_wsServer is not null)
        {
            foreach (var (host, ip, devId) in _wsServer.GetConnectedInboundPeerPcs())
            {
                MergePeer(new PcPeerInfo
                {
                    HostName = host,
                    IpAddress = ip,
                    Port = WebSocketSyncServer.Port,
                    DeviceId = devId,
                    Source = "Inbound"
                });
            }
        }

        return byKey.Values
            .OrderByDescending(p => NetworkHelper.IsSameSubnetAsLocal(p.IpAddress))
            .ThenByDescending(p => p.IsManual)
            .ThenBy(p => p.HostName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private void OnClientCountChanged()
    {
        if (_settings.IsPhoneConnectionEnabled)
        {
            int phoneCount = PhoneLinkedCount;
            if (phoneCount > 0)
            {
                _hadPhoneClient = true;
                _phoneConnectionDropped = false;
            }
            else if (_hadPhoneClient)
            {
                _phoneConnectionDropped = true;
            }
        }

        ConfigurePcSyncSession();
        RefreshUiState();
    }

    private async Task HandleShareRequestWhenReadyAsync(IpcShareRequest req)
    {
        if (req.Target.Equals("pc", StringComparison.OrdinalIgnoreCase))
        {
            if (_settings.IsPeerPcConnectionEnabled && _pcDiscovery is not null)
                await _pcDiscovery.TriggerDiscoveryAsync();

            await DispatchShareRequestAsync(req);
            return;
        }

        if (_wsServer is not null && _settings.IsPhoneConnectionEnabled && PhoneLinkedCount == 0)
        {
            int maxWaitIterations = (_settings.IsPeerPcConnectionEnabled && GetKnownPeersWithInbound().Count > 0) ? 4 : 15;
            for (int i = 0; i < maxWaitIterations && PhoneLinkedCount == 0; i++)
                await Task.Delay(200);
        }

        await DispatchShareRequestAsync(req);
    }

    private async Task DispatchShareRequestAsync(IpcShareRequest req)
    {
        if (req.Target.Equals("pc", StringComparison.OrdinalIgnoreCase))
        {
            await SendToPcPeerAsync(req.Files, req.Text);
            return;
        }

        if (req.Files.Count > 0)
        {
            bool directPhoneWsReady = _settings.IsPhoneConnectionEnabled && (_wsServer?.PhoneLinkedCount ?? 0) > 0;
            if (directPhoneWsReady)
            {
                foreach (string file in req.Files)
                    await SendFileToPhonesAsync(file);
            }
            else if (_settings.IsPeerPcConnectionEnabled)
            {
                (string Ip, int Port, string Label)? relayPeer = TryResolveAvailableRelayPeer(req.Files);
                if (relayPeer is not null)
                    await RelayFilesViaPeerPcAsync(relayPeer.Value, req.Files);
                else
                    await SendFileToPhonesAsync(req.Files[0]);
            }
            else
            {
                await SendFileToPhonesAsync(req.Files[0]);
            }
        }

        if (!string.IsNullOrEmpty(req.Text))
            await SendClipAsync(req.Text);
    }

    private (string Ip, int Port, string Label)? TryResolveAvailableRelayPeer(IReadOnlyList<string> files)
    {
        IReadOnlyList<PcPeerInfo> peers = GetKnownPeersWithInbound();
        if (peers.Count == 0)
            return null;

        if (!string.IsNullOrWhiteSpace(_selectedPeerIp) && !NetworkHelper.IsLocalAddress(_selectedPeerIp))
        {
            PcPeerInfo? selected = peers.FirstOrDefault(p => p.IpAddress.Equals(_selectedPeerIp, StringComparison.Ordinal));
            if (selected is not null)
                return (selected.IpAddress, selected.Port, selected.DisplayLabel);
        }

        if (_pcSyncSession?.IsConnected == true && !string.IsNullOrWhiteSpace(_pcSyncSession.TargetIp))
        {
            PcPeerInfo? active = peers.FirstOrDefault(p => p.IpAddress.Equals(_pcSyncSession.TargetIp, StringComparison.Ordinal));
            if (active is not null)
                return (active.IpAddress, active.Port, active.DisplayLabel);
        }

        if (peers.Count == 1)
            return (peers[0].IpAddress, peers[0].Port, peers[0].DisplayLabel);

        return ResolveTargetPcPeer(files, null);
    }

    private async Task RelayFilesViaPeerPcAsync(
        (string Ip, int Port, string Label) peer,
        IReadOnlyList<string> files)
    {
        var validFiles = files.Where(File.Exists).ToList();
        if (validFiles.Count == 0)
            return;

        var (success, filesSent, error) = await PcPeerTransferService.SendRelayFilesToPhoneAsync(
            peer.Ip,
            peer.Port,
            validFiles,
            _settings.DeviceId);

        if (!success)
        {
            _lastBalloonFilePath = null;
            _trayIcon?.ShowBalloonTip(
                4000,
                "Clip2PC — Phone Relay Failed",
                $"{peer.Label}: {error ?? "No phone connected on relay PC"}",
                WinForms.ToolTipIcon.Warning);
            return;
        }

        foreach (string path in validFiles)
        {
            string fileName = Path.GetFileName(path);
            AddHistoryItem(new SyncHistoryItem
            {
                Direction = SyncDirection.Outgoing,
                Kind = SyncContentKind.File,
                RouteLabel = "PC -> PEER PC -> PHONE",
                Preview = $"[File] {fileName}",
                Transport = "PC+WS",
                Timestamp = DateTime.Now,
                FilePath = path
            });
        }

        string msg = filesSent == 1
            ? $"Relayed \"{Path.GetFileName(validFiles[0])}\" via {peer.Label} to Phone."
            : $"Relayed {filesSent} files via {peer.Label} to Phone.";
        _lastBalloonFilePath = null;
        _trayIcon?.ShowBalloonTip(3000, "Clip2PC — File Relayed to Phone", msg, WinForms.ToolTipIcon.Info);
    }

    private async Task SendToPcPeerAsync(IReadOnlyList<string> files, string? text)
    {
        if (!_settings.IsPeerPcConnectionEnabled)
        {
            _lastBalloonFilePath = null;
            _trayIcon?.ShowBalloonTip(
                3500,
                "Clip2PC Windows — Peer PC Off",
                "Peer PC Connection is turned OFF. Enable it in Clip2PC to send files to another PC.",
                WinForms.ToolTipIcon.Warning);
            return;
        }

        if (_pcDiscovery is null)
            return;

        (string Ip, int Port, string Label)? target = ResolveTargetPcPeer(files, text);
        if (target is null)
            return;

        if (NetworkHelper.IsLocalAddress(target.Value.Ip))
        {
            _lastBalloonFilePath = null;
            _trayIcon?.ShowBalloonTip(
                3500,
                "Clip2PC Windows — Invalid Target",
                $"Cannot send to {target.Value.Ip} because it is this PC's own address.",
                WinForms.ToolTipIcon.Warning);
            return;
        }

        if (files.Count > 0)
        {
            var (success, filesSent, error) = await PcPeerTransferService.SendFilesAsync(
                target.Value.Ip,
                target.Value.Port,
                files,
                _settings.DeviceId);

            if (!success)
            {
                _lastBalloonFilePath = null;
                _trayIcon?.ShowBalloonTip(
                    4000,
                    "Clip2PC Windows — Send Failed",
                    $"Could not reach {target.Value.Label}: {error}",
                    WinForms.ToolTipIcon.Error);
                return;
            }

            foreach (string path in files.Where(File.Exists))
            {
                string fileName = Path.GetFileName(path);
                AddHistoryItem(new SyncHistoryItem
                {
                    Direction = SyncDirection.Outgoing,
                    Kind = SyncContentKind.File,
                    RouteLabel = "PC -> PEER PC",
                    Preview = $"[File] {fileName}",
                    Transport = "PC",
                    Timestamp = DateTime.Now,
                    FilePath = path
                });
            }

            string summary = filesSent == 1
                ? $"Sent \"{Path.GetFileName(files[0])}\" to {target.Value.Label}."
                : $"Sent {filesSent} files to {target.Value.Label}.";

            _lastBalloonFilePath = null;
            _trayIcon?.ShowBalloonTip(3000, "Clip2PC Windows — Sent", summary, WinForms.ToolTipIcon.Info);
        }

        if (!string.IsNullOrEmpty(text))
        {
            var (success, error) = await PcPeerTransferService.SendTextAsync(
                target.Value.Ip,
                target.Value.Port,
                text,
                _settings.DeviceId);

            if (!success)
            {
                _lastBalloonFilePath = null;
                _trayIcon?.ShowBalloonTip(
                    3500,
                    "Clip2PC Windows — Text Send Failed",
                    $"Could not reach {target.Value.Label}: {error}",
                    WinForms.ToolTipIcon.Error);
                return;
            }

            AddHistoryItem(new SyncHistoryItem
            {
                Direction = SyncDirection.Outgoing,
                Kind = SyncContentKind.Text,
                RouteLabel = "PC -> PEER PC",
                Preview = FormatTextPreview(text),
                Transport = "PC",
                Timestamp = DateTime.Now
            });

            _lastBalloonFilePath = null;
            _trayIcon?.ShowBalloonTip(
                2500,
                "Clip2PC Windows — Shared to PC",
                $"Sent text to {target.Value.Label}.",
                WinForms.ToolTipIcon.Info);
        }
    }

    private (string Ip, int Port, string Label)? ResolveTargetPcPeer(IReadOnlyList<string> files, string? text)
    {
        if (_pcDiscovery is null)
            return null;

        IReadOnlyList<PcPeerInfo> peers = GetKnownPeersWithInbound();

        if (!string.IsNullOrWhiteSpace(_selectedPeerIp) && !NetworkHelper.IsLocalAddress(_selectedPeerIp))
        {
            PcPeerInfo? selected = peers.FirstOrDefault(p => p.IpAddress.Equals(_selectedPeerIp, StringComparison.Ordinal));
            if (selected is not null)
                return (selected.IpAddress, selected.Port, selected.DisplayLabel);
        }

        if (peers.Count == 1)
        {
            PcPeerInfo onlyPeer = peers[0];
            SelectPeer(onlyPeer.IpAddress);
            return (onlyPeer.IpAddress, onlyPeer.Port, onlyPeer.DisplayLabel);
        }

        string summary = files.Count > 0
            ? (files.Count == 1 ? $"Send: {Path.GetFileName(files[0])}" : $"Send {files.Count} files")
            : $"Send text: {FormatTextPreview(text ?? string.Empty)}";

        var picker = new PeerPickerWindow(_pcDiscovery, summary, _settings.ManualPeerEndpoint);
        if (picker.ShowDialog() == true &&
            !string.IsNullOrWhiteSpace(picker.SelectedIp) &&
            !NetworkHelper.IsLocalAddress(picker.SelectedIp))
        {
            string pickedIp = picker.SelectedIp;
            int pickedPort = picker.SelectedPort;
            SelectPeer(pickedIp);
            _pcDiscovery.RegisterOrUpdatePeer(pickedIp, pickedIp, pickedPort, "Selected", isManual: false);
            return (pickedIp, pickedPort, $"{pickedIp}:{pickedPort}");
        }

        return null;
    }

    public async Task SendClipAsync(string text)
    {
        if (_wsServer is null || string.IsNullOrEmpty(text))
            return;

        if (!_settings.IsPhoneConnectionEnabled)
        {
            _lastBalloonFilePath = null;
            _trayIcon?.ShowBalloonTip(
                3500,
                "Clip2PC — Phone Connection Off",
                "Phone Connection is turned OFF.",
                WinForms.ToolTipIcon.Warning);
            return;
        }

        if (PhoneLinkedCount == 0)
        {
            _lastBalloonFilePath = null;
            _trayIcon?.ShowBalloonTip(
                3500,
                "Clip2PC — No Phone Connected",
                "Connect your phone first to share text.",
                WinForms.ToolTipIcon.Warning);
            return;
        }

        await _wsServer.BroadcastTextToPhonesAsync(text);
        _btServer?.SendText(text);

        AddHistoryItem(new SyncHistoryItem
        {
            Direction = SyncDirection.Outgoing,
            Kind = SyncContentKind.Text,
            RouteLabel = "PC -> PHONE",
            Preview = FormatTextPreview(text),
            Transport = BuildOutgoingPhoneTransportLabel(),
            Timestamp = DateTime.Now
        });

        _lastBalloonFilePath = null;
        _trayIcon?.ShowBalloonTip(
            2200,
            "Clip2PC — Shared to Phone",
            $"Sent text ({FormatTextPreview(text)}) to phone.",
            WinForms.ToolTipIcon.Info);
    }

    public async Task SendFileToPhonesAsync(string filePath)
    {
        if (_wsServer is null || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return;

        if (!_settings.IsPhoneConnectionEnabled)
        {
            _lastBalloonFilePath = null;
            _trayIcon?.ShowBalloonTip(
                3500,
                "Clip2PC — Phone Connection Off",
                "Phone Connection is turned OFF.",
                WinForms.ToolTipIcon.Warning);
            return;
        }

        try
        {
            var (sent, fileName, byteSize) = await _wsServer.SendFileAsync(filePath);
            if (!sent)
            {
                _lastBalloonFilePath = null;
                _trayIcon?.ShowBalloonTip(
                    3500,
                    "Clip2PC — No Phone Connected",
                    $"Connect your phone first to send \"{fileName}\".",
                    WinForms.ToolTipIcon.Warning);
                return;
            }

            AddHistoryItem(new SyncHistoryItem
            {
                Direction = SyncDirection.Outgoing,
                Kind = SyncContentKind.File,
                RouteLabel = "PC -> PHONE",
                Preview = $"[File] {fileName}",
                Transport = "WS",
                Timestamp = DateTime.Now,
                FilePath = filePath
            });

            _lastBalloonFilePath = null;
            _trayIcon?.ShowBalloonTip(
                2500,
                "Clip2PC — File Sent",
                $"Sent \"{fileName}\" ({FormatByteSize(byteSize)}) to phone.",
                WinForms.ToolTipIcon.Info);
        }
        catch (Exception ex)
        {
            _lastBalloonFilePath = null;
            _trayIcon?.ShowBalloonTip(
                3500,
                "Clip2PC — File Send Failed",
                ex.Message,
                WinForms.ToolTipIcon.Error);
        }
    }

    private void OnRemoteFileReceived(string fileName, string savedFullPath, long byteSize, bool isFromPc)
    {
        Dispatcher.InvokeAsync(() =>
        {
            string route = isFromPc ? "PEER PC -> PC" : "PHONE -> PC";
            string transport = isFromPc ? "PC" : "WS";
            string title = isFromPc ? "Clip2PC Windows — File Received" : "Clip2PC — File Received";
            string body = isFromPc
                ? $"File received from Peer PC: {fileName}\nClick to open Downloads\\Clip2PC"
                : $"File received from Phone: {fileName}\nClick to open Downloads\\Clip2PC";

            AddHistoryItem(new SyncHistoryItem
            {
                Direction = SyncDirection.Incoming,
                Kind = SyncContentKind.File,
                RouteLabel = route,
                Preview = $"[File] {fileName}",
                Transport = transport,
                Timestamp = DateTime.Now,
                FilePath = savedFullPath
            });

            _lastBalloonFilePath = savedFullPath;
            _trayIcon?.ShowBalloonTip(5500, title, body, WinForms.ToolTipIcon.Info);
        });
    }

    private void OnFileRelayedToPhone(string fileName, long byteSize)
    {
        Dispatcher.InvokeAsync(() =>
        {
            AddHistoryItem(new SyncHistoryItem
            {
                Direction = SyncDirection.Incoming,
                Kind = SyncContentKind.File,
                RouteLabel = "PEER PC -> PC -> PHONE",
                Preview = $"[File] {fileName}",
                Transport = "PC+WS",
                Timestamp = DateTime.Now
            });

            _lastBalloonFilePath = null;
            _trayIcon?.ShowBalloonTip(
                3000,
                "Clip2PC — File Relayed to Phone",
                $"Relayed \"{fileName}\" ({FormatByteSize(byteSize)}) from Peer PC to Phone.",
                WinForms.ToolTipIcon.Info);
        });
    }

    private void LogPhoneRejected(string notice)
    {
        AddHistoryItem(new SyncHistoryItem
        {
            Direction = SyncDirection.Incoming,
            Kind = SyncContentKind.Text,
            RouteLabel = "SINGLE PHONE MODE",
            Preview = notice,
            Transport = "SYS",
            Timestamp = DateTime.Now
        });

        _lastBalloonFilePath = null;
        _trayIcon?.ShowBalloonTip(
            3000,
            "Clip2PC — Extra Phone Blocked",
            notice,
            WinForms.ToolTipIcon.Warning);
    }

    public static void OpenReceivedFilesFolder()
    {
        try
        {
            string dir = WebSocketSyncServer.GetReceivedFilesDirectory();
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{dir}\"",
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore shell launch errors
        }
    }

    public static void OpenFolderForFile(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{filePath}\"",
                    UseShellExecute = true
                });
            }
            else
            {
                OpenReceivedFilesFolder();
            }
        }
        catch
        {
            OpenReceivedFilesFolder();
        }
    }

    // =========================================================================
    // Isolated Phone & Peer PC Pipelines + 3-Way Relay (Phone <-> PC-1 <-> PC-2)
    // =========================================================================

    private void OnLocalTextPacketCopied(ClipPacket packet, string _serializedJson)
    {
        string text = packet.Text ?? string.Empty;
        if (string.IsNullOrEmpty(text))
            return;

        string msgId = packet.MsgId ?? packet.Id ?? Guid.NewGuid().ToString("N");
        string preview = FormatTextPreview(text);

        // Dispatch Phone and Peer PC independently so slowness/errors in one never affect the other
        bool canSendPhone = _settings.IsPhoneConnectionEnabled && PhoneLinkedCount > 0;
        bool canSendPc = _settings.IsPeerPcConnectionEnabled && _settings.IsPcClipboardSyncEnabled && PeerPcLinkedCount > 0;

        if (canSendPhone)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    int wsSent = _wsServer is not null ? await _wsServer.BroadcastTextToPhonesAsync(text) : 0;
                    _btServer?.SendText(text);
                    if (wsSent > 0 || (_btServer?.ConnectedCount ?? 0) > 0)
                    {
                        AddHistoryItem(new SyncHistoryItem
                        {
                            Direction = SyncDirection.Outgoing,
                            Kind = SyncContentKind.Text,
                            RouteLabel = "PC -> PHONE",
                            Preview = preview,
                            Transport = BuildOutgoingPhoneTransportLabel(),
                            Timestamp = DateTime.Now
                        });
                    }
                }
                catch
                {
                    // Isolated phone pipeline failure
                }
            });
        }

        if (canSendPc)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    if (await SendTextToPeerPcsAsync(text, msgId, _settings.DeviceId, hop: 0))
                    {
                        AddHistoryItem(new SyncHistoryItem
                        {
                            Direction = SyncDirection.Outgoing,
                            Kind = SyncContentKind.Text,
                            RouteLabel = "PC -> PEER PC",
                            Preview = preview,
                            Transport = "PC",
                            Timestamp = DateTime.Now
                        });
                    }
                }
                catch
                {
                    // Isolated peer PC pipeline failure
                }
            });
        }
    }

    private void OnLocalImageCopied(byte[] pngBytes, int width, int height)
    {
        if (pngBytes.Length == 0)
            return;

        string msgId = Guid.NewGuid().ToString("N");
        string dimText = (width > 0 && height > 0) ? $"{width}×{height} • " : string.Empty;
        string preview = $"[PNG Screenshot • {dimText}{FormatByteSize(pngBytes.Length)}]";

        bool canSendPhone = _settings.IsPhoneConnectionEnabled && (_wsServer?.PhoneLinkedCount ?? 0) > 0;
        bool canSendPc = _settings.IsPeerPcConnectionEnabled && _settings.IsPcClipboardSyncEnabled && PeerPcLinkedCount > 0;

        if (canSendPhone)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    if (_wsServer is not null && await _wsServer.BroadcastImageToPhonesAsync(pngBytes) > 0)
                    {
                        AddHistoryItem(new SyncHistoryItem
                        {
                            Direction = SyncDirection.Outgoing,
                            Kind = SyncContentKind.Image,
                            RouteLabel = "PC -> PHONE",
                            Preview = preview,
                            Transport = "WS",
                            Timestamp = DateTime.Now
                        });
                    }
                }
                catch
                {
                    // Isolated phone pipeline failure
                }
            });
        }

        if (canSendPc)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    if (await SendImageToPeerPcsAsync(pngBytes, msgId, _settings.DeviceId, hop: 0))
                    {
                        AddHistoryItem(new SyncHistoryItem
                        {
                            Direction = SyncDirection.Outgoing,
                            Kind = SyncContentKind.Image,
                            RouteLabel = "PC -> PEER PC",
                            Preview = preview,
                            Transport = "PC",
                            Timestamp = DateTime.Now
                        });
                    }
                }
                catch
                {
                    // Isolated peer PC pipeline failure
                }
            });
        }
    }

    private void OnWebSocketRemoteTextReceived(ClipPacket packet, string remoteIp, bool isFromPc)
    {
        _ = HandleIncomingTextAsync(packet, remoteIp, isFromPc, isFromPc ? "PC" : "WS");
    }

    private void OnOutboundPcTextReceived(ClipPacket packet, string peerIp)
    {
        _ = HandleIncomingTextAsync(packet, peerIp, isFromPc: true, "PC");
    }

    private void OnBluetoothTextReceived(string text, string source)
    {
        if (!_settings.IsPhoneConnectionEnabled)
            return;

        var packet = ClipPacket.CreateText(text, source, msgId: null, originId: "phone", hop: 0);
        _ = HandleIncomingTextAsync(packet, source, isFromPc: false, "BT");
    }

    private async Task HandleIncomingTextAsync(
        ClipPacket packet,
        string remoteSource,
        bool isFromPc,
        string transportLabel)
    {
        string text = packet.Text ?? string.Empty;
        if (string.IsNullOrEmpty(text))
            return;

        if (!isFromPc && !_settings.IsPhoneConnectionEnabled)
            return;

        if (isFromPc && !_settings.IsPeerPcConnectionEnabled)
            return;

        if (isFromPc && string.Equals(packet.OriginId, _settings.DeviceId, StringComparison.Ordinal))
            return;

        string? msgId = packet.MsgId ?? packet.Id;
        string fingerprint = ClipboardDeduplicator.ComputeTextFingerprint(text);
        if (!_deduplicator.TryAcceptIncoming(msgId, fingerprint))
            return;

        // Pre-register echo suppression BEFORE touching Windows clipboard
        _deduplicator.SuppressEcho(fingerprint);
        _clipboardWatcher?.SetTextFromRemote(text);

        int hop = packet.Hop ?? 0;
        string previewText = FormatTextPreview(text);

        if (!isFromPc)
        {
            // Rule 2: Phone -> PC -> (optional 1-hop relay to Peer PC if all 3 toggles are ON)
            bool relayedToPc = false;
            if (hop < 1 && IsThreeWayRelayActive)
            {
                string relayMsgId = msgId ?? Guid.NewGuid().ToString("N");
                try
                {
                    relayedToPc = await SendTextToPeerPcsAsync(text, relayMsgId, "phone", hop: 1);
                }
                catch
                {
                    relayedToPc = false;
                }
            }

            AddHistoryItem(new SyncHistoryItem
            {
                Direction = SyncDirection.Incoming,
                Kind = SyncContentKind.Text,
                RouteLabel = relayedToPc ? "PHONE -> PC -> PEER PC" : "PHONE -> PC",
                Preview = previewText,
                Transport = relayedToPc ? $"{transportLabel}+PC" : transportLabel,
                Timestamp = DateTime.Now
            });
        }
        else
        {
            // Rule 3: Peer PC -> PC -> (optional 1-hop relay to Phone if all 3 toggles are ON)
            bool relayedToPhone = false;
            if (hop < 1 && IsThreeWayRelayActive)
            {
                try
                {
                    int wsPhones = _wsServer is not null ? await _wsServer.BroadcastTextToPhonesAsync(text) : 0;
                    _btServer?.SendText(text);
                    relayedToPhone = wsPhones > 0 || (_btServer?.ConnectedCount ?? 0) > 0;
                }
                catch
                {
                    relayedToPhone = false;
                }
            }

            AddHistoryItem(new SyncHistoryItem
            {
                Direction = SyncDirection.Incoming,
                Kind = SyncContentKind.Text,
                RouteLabel = relayedToPhone ? "PEER PC -> PC -> PHONE" : "PEER PC -> PC",
                Preview = previewText,
                Transport = relayedToPhone ? "PC+WS" : "PC",
                Timestamp = DateTime.Now
            });
        }
    }

    private void OnWebSocketRemoteImageReceived(byte[] imageBytes, string remoteIp, bool isFromPc, ClipPacket? meta)
    {
        _ = HandleIncomingImageAsync(imageBytes, remoteIp, isFromPc, meta);
    }

    private void OnOutboundPcImageReceived(byte[] imageBytes, string peerIp, ClipPacket? meta)
    {
        _ = HandleIncomingImageAsync(imageBytes, peerIp, isFromPc: true, meta);
    }

    private async Task HandleIncomingImageAsync(byte[] imageBytes, string remoteSource, bool isFromPc, ClipPacket? meta)
    {
        if (imageBytes.Length == 0)
            return;

        if (!isFromPc && !_settings.IsPhoneConnectionEnabled)
            return;

        if (isFromPc && !_settings.IsPeerPcConnectionEnabled)
            return;

        if (isFromPc && string.Equals(meta?.OriginId, _settings.DeviceId, StringComparison.Ordinal))
            return;

        string? msgId = meta?.MsgId ?? meta?.Id;
        string fingerprint = ClipboardDeduplicator.ComputeBytesFingerprint(imageBytes);
        if (!_deduplicator.TryAcceptIncoming(msgId, fingerprint))
            return;

        _deduplicator.SuppressEcho(fingerprint);
        _clipboardWatcher?.SetImageFromRemote(imageBytes);

        int hop = meta?.Hop ?? 0;
        string preview = $"[PNG Image • {FormatByteSize(imageBytes.Length)}]";

        if (!isFromPc)
        {
            bool relayedToPc = false;
            if (hop < 1 && IsThreeWayRelayActive)
            {
                string relayMsgId = msgId ?? Guid.NewGuid().ToString("N");
                try
                {
                    relayedToPc = await SendImageToPeerPcsAsync(imageBytes, relayMsgId, "phone", hop: 1);
                }
                catch
                {
                    relayedToPc = false;
                }
            }

            AddHistoryItem(new SyncHistoryItem
            {
                Direction = SyncDirection.Incoming,
                Kind = SyncContentKind.Image,
                RouteLabel = relayedToPc ? "PHONE -> PC -> PEER PC" : "PHONE -> PC",
                Preview = preview,
                Transport = relayedToPc ? "WS+PC" : "WS",
                Timestamp = DateTime.Now
            });
        }
        else
        {
            bool relayedToPhone = false;
            if (hop < 1 && IsThreeWayRelayActive && _wsServer is not null)
            {
                try
                {
                    int wsPhones = await _wsServer.BroadcastImageToPhonesAsync(imageBytes);
                    relayedToPhone = wsPhones > 0;
                }
                catch
                {
                    relayedToPhone = false;
                }
            }

            AddHistoryItem(new SyncHistoryItem
            {
                Direction = SyncDirection.Incoming,
                Kind = SyncContentKind.Image,
                RouteLabel = relayedToPhone ? "PEER PC -> PC -> PHONE" : "PEER PC -> PC",
                Preview = preview,
                Transport = relayedToPhone ? "PC+WS" : "PC",
                Timestamp = DateTime.Now
            });
        }
    }

    /// <summary>
    /// Broadcasts a clipboard text packet across outbound PcPeerSyncSession and/or
    /// active inbound Peer PC sessions (deduplicated per DeviceId/IP so no peer receives duplicates).
    /// </summary>
    private async Task<bool> SendTextToPeerPcsAsync(string text, string msgId, string originId, int hop)
    {
        if (!_settings.IsPeerPcConnectionEnabled || !_settings.IsPcClipboardSyncEnabled)
            return false;

        var pcPacket = ClipPacket.CreateText(text, Environment.MachineName, msgId, originId, hop);
        var sentKeys = new HashSet<string>(StringComparer.Ordinal);
        bool sentAny = false;

        if (_pcSyncSession is not null && await _pcSyncSession.SendTextPacketAsync(pcPacket))
        {
            sentAny = true;
            if (!string.IsNullOrWhiteSpace(_pcSyncSession.ConnectedPeerDeviceId))
                sentKeys.Add($"id:{_pcSyncSession.ConnectedPeerDeviceId}");
            if (!string.IsNullOrWhiteSpace(_pcSyncSession.TargetIp))
                sentKeys.Add($"ip:{_pcSyncSession.TargetIp}");
        }

        if (_wsServer is not null)
        {
            int inboundSent = await _wsServer.SendClipboardTextToPcSessionsAsync(
                pcPacket,
                onlyPeerIp: null,
                alreadySentPeerKeys: sentKeys);
            if (inboundSent > 0)
                sentAny = true;
        }

        return sentAny;
    }

    private async Task<bool> SendImageToPeerPcsAsync(byte[] pngBytes, string msgId, string originId, int hop)
    {
        if (!_settings.IsPeerPcConnectionEnabled || !_settings.IsPcClipboardSyncEnabled || pngBytes.Length == 0)
            return false;

        var sentKeys = new HashSet<string>(StringComparer.Ordinal);
        bool sentAny = false;

        if (_pcSyncSession is not null && await _pcSyncSession.SendImageAsync(pngBytes, msgId, originId, hop))
        {
            sentAny = true;
            if (!string.IsNullOrWhiteSpace(_pcSyncSession.ConnectedPeerDeviceId))
                sentKeys.Add($"id:{_pcSyncSession.ConnectedPeerDeviceId}");
            if (!string.IsNullOrWhiteSpace(_pcSyncSession.TargetIp))
                sentKeys.Add($"ip:{_pcSyncSession.TargetIp}");
        }

        if (_wsServer is not null)
        {
            int inboundSent = await _wsServer.SendClipboardImageToPcSessionsAsync(
                pngBytes,
                msgId,
                originId,
                hop,
                onlyPeerIp: null,
                alreadySentPeerKeys: sentKeys);
            if (inboundSent > 0)
                sentAny = true;
        }

        return sentAny;
    }

    public void AddIncomingTextHistory(string text, string transport)
    {
        AddHistoryItem(new SyncHistoryItem
        {
            Direction = SyncDirection.Incoming,
            Kind = SyncContentKind.Text,
            RouteLabel = "PHONE -> PC",
            Preview = FormatTextPreview(text),
            Transport = transport,
            Timestamp = DateTime.Now
        });
    }

    private string BuildOutgoingPhoneTransportLabel()
    {
        bool hasWs = (_wsServer?.PhoneLinkedCount ?? 0) > 0;
        bool hasBt = (_btServer?.ConnectedCount ?? 0) > 0;

        if (hasWs && hasBt) return "WS+BT";
        if (hasBt) return "BT";
        return "WS";
    }

    private void AddHistoryItem(SyncHistoryItem item)
    {
        Dispatcher.InvokeAsync(() =>
        {
            RecentItems.Insert(0, item);
            while (RecentItems.Count > MaxHistoryItems)
                RecentItems.RemoveAt(RecentItems.Count - 1);

            RefreshUiState();
        });
    }

    private void RefreshUiState()
    {
        int totalLinked = PhoneLinkedCount + PeerPcLinkedCount;
        bool pausedOrDisconnected = IsAutoSyncPaused || IsConnectionDropped;

        if (_trayStatusMenuItem is not null)
        {
            _trayStatusMenuItem.Text = pausedOrDisconnected
                ? "Auto-Sync: Paused / Disconnected"
                : "Auto-Sync: Active";
        }

        if (_pauseMenuItem is not null)
        {
            _pauseMenuItem.Checked = IsAutoSyncPaused;
            _pauseMenuItem.Visible = !pausedOrDisconnected;
        }

        if (_resumeMenuItem is not null)
            _resumeMenuItem.Visible = pausedOrDisconnected;

        if (_trayIcon is not null)
        {
            string tooltip = pausedOrDisconnected
                ? "Clip2PC — Auto-Sync: Paused / Disconnected"
                : (totalLinked > 0
                    ? $"Clip2PC ({PhoneLinkedCount} phone, {PeerPcLinkedCount} PC)"
                    : "Clip2PC — Auto-Sync: Active");

            _trayIcon.Text = tooltip.Length > 63 ? tooltip[..63] : tooltip;
        }

        _popupWindow?.RefreshStatus();
    }

    private static string FormatTextPreview(string text)
    {
        string singleLine = text.ReplaceLineEndings(" ").Trim();
        return singleLine.Length > 48 ? singleLine[..45] + "..." : singleLine;
    }

    private static string FormatByteSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / (1024.0 * 1024.0):F2} MB";
    }

    public void QuitApplication()
    {
        Shutdown();
    }

    private void FlushSettingsOnShutdown()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(_settings.DeviceId))
                AppSettingsService.Save(_settings);
        }
        catch
        {
            // Ignore shutdown flush errors
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        FlushSettingsOnShutdown();
        _ipcCts?.Cancel();
        _ipcCts?.Dispose();

        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        _appDrawingIcon?.Dispose();

        _pcSyncSession?.Dispose();
        _pcDiscovery?.Dispose();
        _clipboardWatcher?.Dispose();
        _wsServer?.Dispose();
        _udpBroadcaster?.Dispose();
        _btServer?.Dispose();

        try { _instanceMutex?.ReleaseMutex(); } catch { }
        _instanceMutex?.Dispose();

        base.OnExit(e);
    }
}
