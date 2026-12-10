using System.Net;
using System.Windows;
using System.Windows.Input;
using Clip2PC.Models;
using Clip2PC.Services;

namespace Clip2PC;

public partial class PeerPickerWindow : Window
{
    private readonly PcPeerDiscoveryService _discovery;

    public string? SelectedIp { get; private set; }
    public int SelectedPort { get; private set; } = WebSocketSyncServer.Port;

    public PeerPickerWindow(
        PcPeerDiscoveryService discovery,
        string summaryLabel,
        string? defaultManualEndpoint)
    {
        _discovery = discovery;
        InitializeComponent();

        PayloadSummaryText.Text = summaryLabel.ToUpperInvariant();
        if (!string.IsNullOrWhiteSpace(defaultManualEndpoint))
            ManualEndpointBox.Text = defaultManualEndpoint;

        RefreshList();
        _discovery.PeersChanged += OnPeersChanged;
        Closed += (_, _) => _discovery.PeersChanged -= OnPeersChanged;
    }

    private void OnPeersChanged() => Dispatcher.InvokeAsync(RefreshList);

    private void RefreshList()
    {
        IReadOnlyList<PcPeerInfo> peers = _discovery.GetPeers();
        PeersListControl.ItemsSource = peers;
        NoPeersText.Visibility = peers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
            DragMove();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private async void ScanButton_Click(object sender, RoutedEventArgs e)
    {
        await _discovery.TriggerDiscoveryAsync();
        RefreshList();
    }

    private void PeerItemButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PcPeerInfo peer })
        {
            SelectedIp = peer.IpAddress;
            SelectedPort = peer.Port;
            DialogResult = true;
            Close();
        }
    }

    private void SendManualButton_Click(object sender, RoutedEventArgs e)
    {
        if (!TryParseEndpoint(ManualEndpointBox.Text, out string ip, out int port))
        {
            System.Windows.MessageBox.Show(
                this,
                "Enter a valid IPv4 address (for example 192.168.137.1 or 192.168.137.1:8888).",
                "Clip2PC Windows",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        if (NetworkHelper.IsLocalAddress(ip))
        {
            System.Windows.MessageBox.Show(
                this,
                $"Cannot target {ip} because it is a local IP address of this PC.",
                "Clip2PC Windows",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        SelectedIp = ip;
        SelectedPort = port;
        DialogResult = true;
        Close();
    }

    public static bool TryParseEndpoint(string? raw, out string ip, out int port)
    {
        ip = string.Empty;
        port = WebSocketSyncServer.Port;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        string trimmed = raw.Trim();
        if (trimmed.StartsWith("ws://", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[5..];
        trimmed = trimmed.TrimEnd('/');

        string[] parts = trimmed.Split(':');
        if (parts.Length == 1)
        {
            if (!IPAddress.TryParse(parts[0].Trim(), out IPAddress? addr))
                return false;
            ip = addr.ToString();
            return true;
        }

        if (parts.Length == 2 &&
            IPAddress.TryParse(parts[0].Trim(), out IPAddress? parsedAddr) &&
            int.TryParse(parts[1].Trim(), out int parsedPort) &&
            parsedPort is > 0 and <= 65535)
        {
            ip = parsedAddr.ToString();
            port = parsedPort;
            return true;
        }

        return false;
    }
}
