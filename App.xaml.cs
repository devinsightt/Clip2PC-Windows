using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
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

    private Mutex? _instanceMutex;
    private CancellationTokenSource? _ipcCts;

    private WinForms.NotifyIcon? _trayIcon;
    private Drawing.Icon? _appDrawingIcon;
    private WinForms.ToolStripMenuItem? _pauseMenuItem;
    private WinForms.ToolStripMenuItem? _resumeMenuItem;
    private WinForms.ToolStripMenuItem? _trayStatusMenuItem;

    private ClipboardWatcher? _clipboardWatcher;
    private WebSocketSyncServer? _wsServer;
    private UdpDiscoveryBroadcaster? _udpBroadcaster;
    private BluetoothRfcommServer? _btServer;

    private MainWindow? _popupWindow;
    private DateTime _lastPopupDeactivatedUtc = DateTime.MinValue;
    private bool _hadConnectedClient;
    private bool _connectionDropped;
    private string? _lastBalloonFilePath;

    public ObservableCollection<SyncHistoryItem> RecentItems { get; } = [];
    public ClipboardWatcher? ClipboardWatcher => _clipboardWatcher;
    public WebSocketSyncServer? WsServer => _wsServer;
    public UdpDiscoveryBroadcaster? UdpBroadcaster => _udpBroadcaster;
    public BluetoothRfcommServer? BtServer => _btServer;

    public bool IsAutoSyncPaused => _clipboardWatcher?.IsPaused ?? false;
    public bool IsAutoSyncEnabled => !IsAutoSyncPaused;
    public bool IsConnectionDropped => _connectionDropped || !(_wsServer?.IsListening ?? false);

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        string? sendFilePath = ParseSendFileArg(e.Args);
        bool startMinimized = IsMinimizedArgPresent(e.Args);
        ShareActivationPayload? sharePayload = await WinRtShareTargetService.TryExtractShareTargetAsync();

        _instanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            if (sharePayload is not null)
            {
                WinRtShareTargetService.LogBreadcrumb(
                    $"Forwarding ShareTarget payload to active instance (files={sharePayload.FilePaths.Count}, hasText={!string.IsNullOrEmpty(sharePayload.Text)}).");

                foreach (string file in sharePayload.FilePaths)
                    await SendIpcMessageToActiveInstanceAsync($"SEND_FILE|{file}");

                if (!string.IsNullOrEmpty(sharePayload.Text))
                {
                    string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(sharePayload.Text));
                    await SendIpcMessageToActiveInstanceAsync($"SEND_TEXT_B64|{b64}");
                }

                WinRtShareTargetService.LogBreadcrumb("ShareTarget IPC handoff complete; exiting helper instance.");
            }
            else if (!string.IsNullOrWhiteSpace(sendFilePath))
            {
                await SendIpcMessageToActiveInstanceAsync($"SEND_FILE|{sendFilePath}");
            }
            else if (!startMinimized)
            {
                await SendIpcMessageToActiveInstanceAsync("SHOW_POPUP");
            }

            Shutdown(0);
            return;
        }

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
            _ = Dispatcher.InvokeAsync(() => SendSharePayloadWhenReadyAsync(sharePayload));
            return;
        }

        if (!string.IsNullOrWhiteSpace(sendFilePath))
        {
            _ = Dispatcher.InvokeAsync(() => SendFileWhenReadyAsync(sendFilePath));
            return;
        }

        // Run quietly in the System Tray when launched with --minimized or -minimized (auto-start on boot)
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

    private static string? ParseSendFileArg(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg.Equals("--send-file", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                return args[i + 1].Trim('"');

            if (arg.StartsWith("--send-file=", StringComparison.OrdinalIgnoreCase))
                return arg["--send-file=".Length..].Trim('"');

            if (arg.StartsWith('-'))
                continue;

            string candidate = arg.Trim('"');
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                return candidate;
        }
        return null;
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
        _clipboardWatcher = new ClipboardWatcher(Dispatcher);
        _wsServer = new WebSocketSyncServer();
        _udpBroadcaster = new UdpDiscoveryBroadcaster();
        _btServer = new BluetoothRfcommServer();

        _clipboardWatcher.TextPacketCopied += OnLocalTextPacketCopied;
        _clipboardWatcher.ImageCopied += OnLocalImageCopied;

        _wsServer.ImageReceived += OnRemoteImageReceived;
        _wsServer.FileReceived += OnRemoteFileReceived;
        _wsServer.ClientCountChanged += _ => Dispatcher.Invoke(OnClientCountChanged);

        _btServer.TextReceived += OnRemoteTextReceived;
        _btServer.StatusChanged += () => Dispatcher.Invoke(OnClientCountChanged);

        // Always start Auto-Sync active/running by default on launch
        _clipboardWatcher.IsPaused = false;
        _clipboardWatcher.Start();
        _wsServer.Start();
        _udpBroadcaster.Start();
        _btServer.Start();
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

        // If popup just hid because clicking the tray icon deactivated it, don't immediately reopen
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

    public void TogglePauseSync()
    {
        SetAutoSyncEnabled(!IsAutoSyncEnabled);
    }

    public void SetAutoSyncEnabled(bool enabled)
    {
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
        if (_clipboardWatcher is null)
            return;

        _clipboardWatcher.IsPaused = false;
        _connectionDropped = false;

        if (_wsServer is not null && !_wsServer.IsListening)
            _wsServer.Start();

        if (_udpBroadcaster is not null && !_udpBroadcaster.IsRunning)
            _udpBroadcaster.Start();

        if (_btServer is not null &&
            (_btServer.Status == BluetoothServerStatus.Unavailable || _btServer.Status == BluetoothServerStatus.Error))
        {
            _btServer.Restart();
        }

        RefreshUiState();
    }

    private void OnClientCountChanged()
    {
        int totalConnected = (_wsServer?.ConnectedCount ?? 0) + (_btServer?.ConnectedCount ?? 0);
        if (totalConnected > 0)
        {
            _hadConnectedClient = true;
            _connectionDropped = false;
        }
        else if (_hadConnectedClient)
        {
            _connectionDropped = true;
        }

        RefreshUiState();
    }

    private async Task SendSharePayloadWhenReadyAsync(ShareActivationPayload payload)
    {
        if (_wsServer is null)
            return;

        for (int i = 0; i < 15 && _wsServer.ConnectedCount == 0; i++)
            await Task.Delay(200);

        foreach (string file in payload.FilePaths)
            await SendFileToPhonesAsync(file);

        if (!string.IsNullOrEmpty(payload.Text))
            await SendClipAsync(payload.Text);
    }

    public async Task SendClipAsync(string text)
    {
        if (_wsServer is null || string.IsNullOrEmpty(text))
            return;

        if (_wsServer.ConnectedCount == 0)
        {
            _lastBalloonFilePath = null;
            _trayIcon?.ShowBalloonTip(
                3500,
                "Clip2PC — No Phone Connected",
                "Connect your phone first to share text.",
                WinForms.ToolTipIcon.Warning);
            return;
        }

        await _wsServer.SendClipAsync(text);
        _btServer?.SendText(text);

        AddHistoryItem(new SyncHistoryItem
        {
            Direction = SyncDirection.Outgoing,
            Kind = SyncContentKind.Text,
            Preview = FormatTextPreview(text),
            Transport = BuildOutgoingTextTransportLabel(),
            Timestamp = DateTime.Now
        });

        _lastBalloonFilePath = null;
        _trayIcon?.ShowBalloonTip(
            2200,
            "Clip2PC — Shared to Phone",
            $"Sent text ({FormatTextPreview(text)}) to phone.",
            WinForms.ToolTipIcon.Info);
    }

    private async Task SendFileWhenReadyAsync(string filePath)
    {
        if (_wsServer is null)
            return;

        // If launched cold from Explorer context menu, give auto-discovery up to 3s to connect
        for (int i = 0; i < 15 && _wsServer.ConnectedCount == 0; i++)
            await Task.Delay(200);

        await SendFileToPhonesAsync(filePath);
    }

    public async Task SendFileToPhonesAsync(string filePath)
    {
        if (_wsServer is null || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return;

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
                Preview = $"PC -> PHONE (File): {fileName}",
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

    private void OnRemoteFileReceived(string fileName, string savedFullPath, long byteSize)
    {
        Dispatcher.InvokeAsync(() =>
        {
            AddHistoryItem(new SyncHistoryItem
            {
                Direction = SyncDirection.Incoming,
                Kind = SyncContentKind.File,
                Preview = $"PHONE -> PC (File): {fileName}",
                Transport = "WS",
                Timestamp = DateTime.Now,
                FilePath = savedFullPath
            });

            _lastBalloonFilePath = savedFullPath;
            _trayIcon?.ShowBalloonTip(
                5500,
                "Clip2PC — File Received",
                $"File received from Phone: {fileName}\nClick to open Downloads\\Clip2PC",
                WinForms.ToolTipIcon.Info);
        });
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

    private async void OnLocalTextPacketCopied(ClipPacket packet, string serializedJson)
    {
        if (_wsServer is not null)
            await _wsServer.BroadcastJsonAsync(serializedJson);

        _btServer?.SendJson(serializedJson);

        string preview = FormatTextPreview(packet.Text ?? string.Empty);
        string transport = BuildOutgoingTextTransportLabel();
        AddHistoryItem(new SyncHistoryItem
        {
            Direction = SyncDirection.Outgoing,
            Kind = SyncContentKind.Text,
            Preview = preview,
            Transport = transport,
            Timestamp = DateTime.Now
        });
    }

    private async void OnLocalImageCopied(byte[] pngBytes, int width, int height)
    {
        if (_wsServer is not null)
            await _wsServer.BroadcastImageAsync(pngBytes);

        string dimText = (width > 0 && height > 0) ? $"{width}×{height} • " : string.Empty;
        string sizeText = FormatByteSize(pngBytes.Length);

        AddHistoryItem(new SyncHistoryItem
        {
            Direction = SyncDirection.Outgoing,
            Kind = SyncContentKind.Image,
            Preview = $"[PNG Screenshot • {dimText}{sizeText}]",
            Transport = "WS",
            Timestamp = DateTime.Now
        });
    }

    private void OnRemoteTextReceived(string text, string source)
    {
        _clipboardWatcher?.SetTextFromRemote(text);
        string transport = source.StartsWith("BT ", StringComparison.Ordinal) ? "BT" : "WS";
        AddIncomingTextHistory(text, transport);
    }

    public void AddIncomingTextHistory(string text, string transport)
    {
        AddHistoryItem(new SyncHistoryItem
        {
            Direction = SyncDirection.Incoming,
            Kind = SyncContentKind.Text,
            Preview = $"PHONE -> PC: {FormatTextPreview(text)}",
            Transport = transport,
            Timestamp = DateTime.Now
        });
    }

    private void OnRemoteImageReceived(byte[] imageBytes, string source)
    {
        _clipboardWatcher?.SetImageFromRemote(imageBytes);

        AddHistoryItem(new SyncHistoryItem
        {
            Direction = SyncDirection.Incoming,
            Kind = SyncContentKind.Image,
            Preview = $"[PNG Image • {FormatByteSize(imageBytes.Length)}]",
            Transport = "WS",
            Timestamp = DateTime.Now
        });
    }

    private string BuildOutgoingTextTransportLabel()
    {
        bool hasWs = (_wsServer?.ConnectedCount ?? 0) > 0;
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
        int totalConnected = (_wsServer?.ConnectedCount ?? 0) + (_btServer?.ConnectedCount ?? 0);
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
                : (totalConnected > 0
                    ? $"Clip2PC ({totalConnected} device{(totalConnected == 1 ? "" : "s")} connected)"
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

    protected override void OnExit(ExitEventArgs e)
    {
        _ipcCts?.Cancel();
        _ipcCts?.Dispose();

        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        _appDrawingIcon?.Dispose();

        _clipboardWatcher?.Dispose();
        _wsServer?.Dispose();
        _udpBroadcaster?.Dispose();
        _btServer?.Dispose();

        try { _instanceMutex?.ReleaseMutex(); } catch { }
        _instanceMutex?.Dispose();

        base.OnExit(e);
    }
}
