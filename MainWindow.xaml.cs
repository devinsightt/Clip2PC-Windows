using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Clip2PC.Services;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;

namespace Clip2PC;

public partial class MainWindow : Window
{
    private readonly App _app;
    private IReadOnlyList<NetworkEndpointInfo> _endpoints = [];
    private int _selectedEndpointIndex;
    private bool _suppressStartupToggleEvent;
    private bool _suppressAutoSyncToggleEvent;

    public MainWindow(App app)
    {
        _app = app;
        InitializeComponent();

        HistoryListControl.ItemsSource = _app.RecentItems;
        _suppressAutoSyncToggleEvent = true;
        AutoSyncToggle.IsChecked = _app.IsAutoSyncEnabled;
        _suppressAutoSyncToggleEvent = false;

        LoadInitialSystemState();
        RefreshNetworkAndQr();
        RefreshStatus();
    }

    public void ShowNearTaskbar()
    {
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
        int wsCount = _app.WsServer?.ConnectedCount ?? 0;
        int btCount = _app.BtServer?.ConnectedCount ?? 0;
        int total = wsCount + btCount;

        ConnectionBadgeText.Text = total == 1 ? "1 LINKED" : $"{total} LINKED";
        ConnectionDot.Fill = total > 0
            ? new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99))
            : new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF));

        WsDot.Fill = (_app.WsServer?.IsListening ?? false)
            ? new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99))
            : new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));

        UdpDot.Fill = (_app.UdpBroadcaster?.IsRunning ?? false)
            ? new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99))
            : new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));

        BluetoothServerStatus btStatus = _app.BtServer?.Status ?? BluetoothServerStatus.Unavailable;
        Brush btColor = btStatus switch
        {
            BluetoothServerStatus.Connected => new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99)),
            BluetoothServerStatus.Listening => new SolidColorBrush(Color.FromRgb(0xFF, 0x6B, 0x4A)),
            _ => new SolidColorBrush(Color.FromRgb(0x70, 0x70, 0x78))
        };
        BtDot.Fill = btColor;
        FooterBtText.Text = $"BT SPP: {_app.BtServer?.StatusText ?? "Unavailable"}";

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
        if (_suppressAutoSyncToggleEvent)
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

    private void StartupCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressStartupToggleEvent)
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
