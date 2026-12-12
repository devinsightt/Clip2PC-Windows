using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Clip2PC.Models;
using Clip2PC.Services;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;

namespace Clip2PC;

public partial class MainWindow : Window
{
    private sealed record PcPeerChipView(
        PcPeerInfo Peer,
        string Label,
        Brush ChipBackground,
        Brush ChipBorder);

    private readonly App _app;
    private IReadOnlyList<NetworkEndpointInfo> _endpoints = [];
    private int _selectedEndpointIndex;
    private bool _isInitializing = true;
    private bool _suppressStartupToggleEvent;
    private bool _suppressAutoSyncToggleEvent;
    private bool _suppressPhoneToggleEvent;
    private bool _suppressSinglePhoneToggleEvent;
    private bool _suppressPeerPcToggleEvent;
    private bool _suppressPcSyncToggleEvent;

    public MainWindow(App app)
    {
        _app = app;
        _isInitializing = true;
        InitializeComponent();

        HistoryListControl.ItemsSource = _app.RecentItems;
        ManualPeerTextBox.Text = string.IsNullOrWhiteSpace(_app.ManualPeerEndpoint)
            ? string.Empty
            : _app.ManualPeerEndpoint;

        LoadInitialSystemState();
        SyncUiFromSettings();
        RefreshNetworkAndQr();
        RefreshStatus();
        _isInitializing = false;
    }

    public void SyncUiFromSettings()
    {
        _suppressAutoSyncToggleEvent = true;
        AutoSyncToggle.IsChecked = _app.IsAutoSyncEnabled;
        _suppressAutoSyncToggleEvent = false;

        _suppressPhoneToggleEvent = true;
        PhoneConnectionToggle.IsChecked = _app.IsPhoneConnectionEnabled;
        _suppressPhoneToggleEvent = false;

        _suppressSinglePhoneToggleEvent = true;
        SinglePhoneModeToggle.IsChecked = _app.IsSinglePhoneModeEnabled;
        _suppressSinglePhoneToggleEvent = false;

        _suppressPeerPcToggleEvent = true;
        PeerPcConnectionToggle.IsChecked = _app.IsPeerPcConnectionEnabled;
        _suppressPeerPcToggleEvent = false;

        _suppressPcSyncToggleEvent = true;
        PcClipboardSyncToggle.IsChecked = _app.IsPcClipboardSyncEnabled;
        _suppressPcSyncToggleEvent = false;

        bool peerPcEnabled = _app.IsPeerPcConnectionEnabled;
        PcClipboardSyncToggle.IsEnabled = peerPcEnabled;
        PcClipboardSyncToggle.Opacity = peerPcEnabled ? 1.0 : 0.45;
        ScanPeersButton.IsEnabled = peerPcEnabled;
        ManualPeerTextBox.IsEnabled = peerPcEnabled;
        LinkPeerButton.IsEnabled = peerPcEnabled;
    }

    public void ShowNearTaskbar()
    {
        SyncUiFromSettings();
        RefreshNetworkAndQr();
        RefreshStatus();
        PositionNearTaskbar();

        if (!IsVisible)
            Show();

        Activate();
    }

    public void HidePopup()
    {
        if (IsVisible)
            Hide();
    }

    public void RefreshStatus()
    {
        SyncUiFromSettings();

        int phoneCount = _app.PhoneLinkedCount;
        int peerPcCount = _app.PeerPcLinkedCount;
        int total = phoneCount + peerPcCount;
        bool phoneEnabled = _app.IsPhoneConnectionEnabled;

        ConnectionBadgeText.Text = total == 1 ? "1 LINKED" : $"{total} LINKED";
        ConnectionDot.Fill = total > 0
            ? new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99))
            : new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF));

        if (!phoneEnabled)
        {
            PhoneStatusText.Text = "OFF";
            PhoneStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x6B, 0x4A));
        }
        else if (phoneCount > 0)
        {
            PhoneStatusText.Text = $"{phoneCount} LINKED";
            PhoneStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99));
        }
        else
        {
            PhoneStatusText.Text = "ON";
            PhoneStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99));
        }

        WsDot.Fill = (_app.WsServer?.IsListening ?? false)
            ? new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99))
            : new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));

        UdpDot.Fill = (phoneEnabled && (_app.UdpBroadcaster?.IsRunning ?? false))
            ? new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99))
            : new SolidColorBrush(Color.FromRgb(0x70, 0x70, 0x78));

        BluetoothServerStatus btStatus = _app.BtServer?.Status ?? BluetoothServerStatus.Unavailable;
        Brush btColor = !phoneEnabled
            ? new SolidColorBrush(Color.FromRgb(0x70, 0x70, 0x78))
            : btStatus switch
            {
                BluetoothServerStatus.Connected => new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99)),
                BluetoothServerStatus.Listening => new SolidColorBrush(Color.FromRgb(0xFF, 0x6B, 0x4A)),
                _ => new SolidColorBrush(Color.FromRgb(0x70, 0x70, 0x78))
            };
        BtDot.Fill = btColor;
        FooterBtText.Text = phoneEnabled
            ? $"BT SPP: {_app.BtServer?.StatusText ?? "Unavailable"}"
            : "BT SPP: Off";

        bool paused = _app.IsAutoSyncPaused;
        bool dropped = _app.IsConnectionDropped;
        bool pausedOrDisconnected = paused || dropped;

        _suppressAutoSyncToggleEvent = true;
        AutoSyncToggle.IsChecked = !paused;
        _suppressAutoSyncToggleEvent = false;

        if (pausedOrDisconnected)
        {
            AutoSyncDot.Fill = new SolidColorBrush(Color.FromRgb(0xFF, 0x6B, 0x4A));
            AutoSyncStatusText.Text = "Auto-Sync: Paused / Disconnected";
            AutoSyncStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x6B, 0x4A));
            ResumeBanner.Visibility = Visibility.Visible;
        }
        else
        {
            AutoSyncDot.Fill = new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99));
            AutoSyncStatusText.Text = "Auto-Sync: Active";
            AutoSyncStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99));
            ResumeBanner.Visibility = Visibility.Collapsed;
        }

        EmptyHistoryText.Visibility = _app.RecentItems.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        RefreshPcPeersUi();
    }

    private void RefreshPcPeersUi()
    {
        bool peerPcEnabled = _app.IsPeerPcConnectionEnabled;

        _suppressPeerPcToggleEvent = true;
        PeerPcConnectionToggle.IsChecked = peerPcEnabled;
        _suppressPeerPcToggleEvent = false;

        _suppressPcSyncToggleEvent = true;
        PcClipboardSyncToggle.IsChecked = _app.IsPcClipboardSyncEnabled;
        _suppressPcSyncToggleEvent = false;

        PcClipboardSyncToggle.IsEnabled = peerPcEnabled;
        PcClipboardSyncToggle.Opacity = peerPcEnabled ? 1.0 : 0.45;
        ScanPeersButton.IsEnabled = peerPcEnabled;
        ManualPeerTextBox.IsEnabled = peerPcEnabled;
        LinkPeerButton.IsEnabled = peerPcEnabled;

        if (!peerPcEnabled)
        {
            PcPeersListControl.ItemsSource = null;
            PcPeersListControl.Visibility = Visibility.Collapsed;
            PcPeerDot.Fill = new SolidColorBrush(Color.FromRgb(0x70, 0x70, 0x78));
            PcPeerStatusText.Text = "OFF";
            PcPeerStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x6B, 0x4A));
            return;
        }

        IReadOnlyList<PcPeerInfo> peers = _app.GetKnownPeersWithInbound();
        string? selectedIp = _app.SelectedPeerIp;
        int linkedCount = _app.PeerPcLinkedCount;

        var activeBg = new SolidColorBrush(Color.FromRgb(0x0E, 0xA5, 0xE9));
        var activeBorder = new SolidColorBrush(Color.FromRgb(0x2D, 0xD4, 0xBF));
        var idleBg = new SolidColorBrush(Color.FromRgb(0x16, 0x16, 0x18));
        var idleBorder = new SolidColorBrush(Color.FromRgb(0x2C, 0x2C, 0x32));

        var chips = peers.Select(p =>
        {
            bool isSelected = !string.IsNullOrWhiteSpace(selectedIp) &&
                              p.IpAddress.Equals(selectedIp, StringComparison.Ordinal);
            return new PcPeerChipView(
                p,
                p.DisplayLabel,
                isSelected ? activeBg : idleBg,
                isSelected ? activeBorder : idleBorder);
        }).ToList();

        PcPeersListControl.ItemsSource = chips;
        PcPeersListControl.Visibility = chips.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        if (linkedCount > 0)
        {
            PcPeerDot.Fill = new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99));
            PcPeerStatusText.Text = "LINKED";
            PcPeerStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99));
        }
        else if (chips.Count == 0)
        {
            PcPeerDot.Fill = new SolidColorBrush(Color.FromRgb(0x70, 0x70, 0x78));
            PcPeerStatusText.Text = "NO PEERS";
            PcPeerStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0xA0, 0xA0, 0xA0));
        }
        else
        {
            PcPeerDot.Fill = new SolidColorBrush(Color.FromRgb(0x2D, 0xD4, 0xBF));
            PcPeerStatusText.Text = $"{chips.Count} PEER{(chips.Count == 1 ? "" : "S")}";
            PcPeerStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0x2D, 0xD4, 0xBF));
        }
    }

    private void LoadInitialSystemState()
    {
        _suppressStartupToggleEvent = true;
        StartupCheckBox.IsChecked = SystemIntegrationService.IsStartWithWindowsEnabled();
        _suppressStartupToggleEvent = false;

        _ = Task.Run(() =>
        {
            bool configured = SystemIntegrationService.AreFirewallRulesConfigured();
            Dispatcher.InvokeAsync(() => UpdateFirewallUiState(configured));
        });
    }

    private void UpdateFirewallUiState(bool configured)
    {
        if (configured)
        {
            FirewallStatusText.Text = "PORTS 8888 & 8889 ALLOWED";
            FirewallStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99));
            FirewallButton.Content = "Re-apply";
        }
        else
        {
            FirewallStatusText.Text = "ALLOW PORTS 8888 & 8889";
            FirewallStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0xA0, 0xA0, 0xA0));
            FirewallButton.Content = "Add Rules";
        }
    }

    private void RefreshNetworkAndQr()
    {
        _endpoints = NetworkHelper.GetActiveIPv4Endpoints();
        if (_endpoints.Count == 0)
        {
            EndpointText.Text = $"127.0.0.1:{WebSocketSyncServer.Port}";
            AdapterLabelText.Text = "NO ACTIVE NETWORK";
            CycleIpButton.IsEnabled = false;
            QrCodeImage.Source = QrCodeGenerator.GenerateBitmap($"ws://127.0.0.1:{WebSocketSyncServer.Port}");
            return;
        }

        if (_selectedEndpointIndex >= _endpoints.Count)
            _selectedEndpointIndex = 0;

        NetworkEndpointInfo current = _endpoints[_selectedEndpointIndex];
        string ipPort = $"{current.Address}:{WebSocketSyncServer.Port}";
        string wsUrl = $"ws://{ipPort}";

        EndpointText.Text = ipPort;
        AdapterLabelText.Text = current.InterfaceName.ToUpperInvariant();
        CycleIpButton.IsEnabled = _endpoints.Count > 1;
        QrCodeImage.Source = QrCodeGenerator.GenerateBitmap(wsUrl);
    }

    private void PositionNearTaskbar()
    {
        Rect workArea = SystemParameters.WorkArea;
        const double margin = 12;

        // Handle taskbar docked at bottom, right, top, or left cleanly
        double left = workArea.Right - Width - margin;
        double top = workArea.Bottom - Height - margin;

        if (workArea.Top > 0)
        {
            // Taskbar at top
            top = workArea.Top + margin;
        }
        else if (workArea.Left > 0)
        {
            // Taskbar at left
            left = workArea.Left + margin;
        }

        Left = left;
        Top = top;
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
            DragMove();
    }

    private void HideButton_Click(object sender, RoutedEventArgs e) => HidePopup();

    private void CopyUrlButton_Click(object sender, RoutedEventArgs e) => CopyCurrentWsUrl();

    private void QrCode_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) => CopyCurrentWsUrl();

    private void CopyCurrentWsUrl()
    {
        string wsUrl = $"ws://{EndpointText.Text}";
        _app.ClipboardWatcher?.SetTextFromRemote(wsUrl);
        CopyIpButton.Content = "Copied!";
        _ = ResetCopyLabelAsync();
    }

    private async Task ResetCopyLabelAsync()
    {
        await Task.Delay(1400);
        CopyIpButton.Content = "Copy URL";
    }

    private void CycleIpButton_Click(object sender, RoutedEventArgs e)
    {
        if (_endpoints.Count <= 1)
            return;

        _selectedEndpointIndex = (_selectedEndpointIndex + 1) % _endpoints.Count;
        RefreshNetworkAndQr();
    }

    private void AutoSyncToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || _suppressAutoSyncToggleEvent)
            return;

        _app.SetAutoSyncEnabled(AutoSyncToggle.IsChecked == true);
    }

    private void ResumeAutoSyncButton_Click(object sender, RoutedEventArgs e) => _app.ResumeAutoSync();

    private void HistoryItem_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: Models.SyncHistoryItem item } &&
            item.Kind == Models.SyncContentKind.File &&
            !string.IsNullOrWhiteSpace(item.FilePath))
        {
            App.OpenFolderForFile(item.FilePath);
        }
    }

    private async void ScanPeersButton_Click(object sender, RoutedEventArgs e)
    {
        PcPeerStatusText.Text = "SCANNING...";
        if (_app.PcDiscovery is not null)
            await _app.PcDiscovery.TriggerDiscoveryAsync();
        RefreshPcPeersUi();
    }

    private void PhoneConnectionToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || _suppressPhoneToggleEvent)
            return;

        _app.SetPhoneConnectionEnabled(PhoneConnectionToggle.IsChecked == true);
    }

    private void SinglePhoneModeToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || _suppressSinglePhoneToggleEvent)
            return;

        _app.SetSinglePhoneModeEnabled(SinglePhoneModeToggle.IsChecked == true);
    }

    private void PeerPcConnectionToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || _suppressPeerPcToggleEvent)
            return;

        _app.SetPeerPcConnectionEnabled(PeerPcConnectionToggle.IsChecked == true);
    }

    private void PcClipboardSyncToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || _suppressPcSyncToggleEvent)
            return;

        _app.SetPcClipboardSyncEnabled(PcClipboardSyncToggle.IsChecked == true);
    }

    private void SelectPeerChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PcPeerChipView chip })
            _app.SelectPeer(chip.Peer.IpAddress);
    }

    private void SaveManualPeerButton_Click(object sender, RoutedEventArgs e)
    {
        var (success, error) = _app.SaveManualPeerEndpoint(ManualPeerTextBox.Text);
        if (!success)
        {
            PcPeerStatusText.Text = error ?? "INVALID IP";
            PcPeerStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x6B, 0x4A));
            return;
        }

        LinkPeerButton.Content = "Linked!";
        _ = ResetLinkLabelAsync();
    }

    private async Task ResetLinkLabelAsync()
    {
        await Task.Delay(1400);
        LinkPeerButton.Content = "Link PC";
    }

    private void StartupCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || _suppressStartupToggleEvent)
            return;

        bool enable = StartupCheckBox.IsChecked == true;
        if (!SystemIntegrationService.SetStartWithWindows(enable))
        {
            _suppressStartupToggleEvent = true;
            StartupCheckBox.IsChecked = !enable;
            _suppressStartupToggleEvent = false;
        }
    }

    private async void FirewallButton_Click(object sender, RoutedEventArgs e)
    {
        FirewallButton.IsEnabled = false;
        FirewallButton.Content = "Applying...";

        var (success, message) = await SystemIntegrationService.AddFirewallRulesAsync();

        FirewallButton.IsEnabled = true;
        if (success)
        {
            UpdateFirewallUiState(true);
        }
        else
        {
            FirewallStatusText.Text = message.ToUpperInvariant();
            FirewallStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x6B, 0x4A));
            FirewallButton.Content = "Retry";
        }
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        RefreshNetworkAndQr();
        if (_app.BtServer?.Status == BluetoothServerStatus.Unavailable ||
            _app.BtServer?.Status == BluetoothServerStatus.Error)
        {
            _app.BtServer.Restart();
        }
        RefreshStatus();
    }

    private void QuitButton_Click(object sender, RoutedEventArgs e) => _app.QuitApplication();
}
