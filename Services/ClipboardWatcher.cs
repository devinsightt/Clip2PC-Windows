using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Clip2PC.Models;
using Clipboard = System.Windows.Clipboard;
using DataFormats = System.Windows.DataFormats;

namespace Clip2PC.Services;

/// <summary>
/// Watches the Windows clipboard using native Win32 AddClipboardFormatListener
/// on a persistent message-only/hidden HwndSource window for 0ms detection.
/// </summary>
public sealed class ClipboardWatcher : IDisposable
{
    private const int WM_CLIPBOARDUPDATE = 0x031D;
    private const int MaxClipboardRetries = 5;
    private const int MaxImageBytes = 20 * 1024 * 1024; // 20 MB safety cap

    private readonly Dispatcher _dispatcher;
    private readonly ClipboardDeduplicator _deduplicator;
    private HwndSource? _hwndSource;
    private bool _isPaused;
    private bool _disposed;

    private uint _lastProgrammaticSeq;
    private volatile bool _isWritingClipboard;
    private string? _suppressedHash;
    private DateTime _suppressedUntilUtc = DateTime.MinValue;

    private string? _lastLocalHash;
    private DateTime _lastLocalTimeUtc = DateTime.MinValue;

    public event Action<ClipPacket, string>? TextPacketCopied;
    public event Action<byte[], int, int>? ImageCopied;
    public event Action<string>? ErrorOccurred;

    public ClipboardDeduplicator Deduplicator => _deduplicator;

    public bool IsPaused
    {
        get => _isPaused;
        set => _isPaused = value;
    }

    public ClipboardWatcher(Dispatcher dispatcher, ClipboardDeduplicator? deduplicator = null)
    {
        _dispatcher = dispatcher;
        _deduplicator = deduplicator ?? new ClipboardDeduplicator();
    }

    public void Start()
    {
        if (_hwndSource is not null)
            return;

        // Create a dedicated hidden HWND on the WPF UI thread so clipboard events
        // continue arriving even when the popup window is closed/hidden.
        var parameters = new HwndSourceParameters("Clip2PC_ClipboardSink")
        {
            Width = 0,
            Height = 0,
            PositionX = 0,
            PositionY = 0,
            WindowStyle = 0 // WS_OVERLAPPED invisible 0x0 window
        };

        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);

        if (!AddClipboardFormatListener(_hwndSource.Handle))
        {
            int err = Marshal.GetLastWin32Error();
            ErrorOccurred?.Invoke($"AddClipboardFormatListener failed (Win32 {err})");
        }
    }

    public void SetTextFromRemote(string text)
    {
        if (string.IsNullOrEmpty(text))
            return;

        string hash = ComputeHash(Encoding.UTF8.GetBytes(text));

        _dispatcher.InvokeAsync(async () =>
        {
            MarkSuppressed(hash);
            for (int attempt = 0; attempt < MaxClipboardRetries; attempt++)
            {
                try
                {
                    _isWritingClipboard = true;
                    try
                    {
                        Clipboard.SetText(text);
                        _lastProgrammaticSeq = GetClipboardSequenceNumber();
                    }
                    finally
                    {
                        _isWritingClipboard = false;
                    }
                    return;
                }
                catch (COMException)
                {
                    await Task.Delay(35);
                }
            }
        });
    }

    public void SetImageFromRemote(byte[] imageBytes)
    {
        if (imageBytes.Length == 0 || imageBytes.Length > MaxImageBytes)
            return;

        _dispatcher.InvokeAsync(async () =>
        {
            try
            {
                using var ms = new MemoryStream(imageBytes);
                var decoder = BitmapDecoder.Create(
                    ms,
                    BitmapCreateOptions.PreservePixelFormat,
                    BitmapCacheOption.OnLoad);

                if (decoder.Frames.Count == 0)
                    return;

                BitmapSource frame = decoder.Frames[0];
                if (frame.CanFreeze)
                    frame.Freeze();

                MarkSuppressed(ComputeHash(imageBytes));

                for (int attempt = 0; attempt < MaxClipboardRetries; attempt++)
                {
                    try
                    {
                        _isWritingClipboard = true;
                        try
                        {
                            Clipboard.SetImage(frame);
                            _lastProgrammaticSeq = GetClipboardSequenceNumber();
                        }
                        finally
                        {
                            _isWritingClipboard = false;
                        }
                        return;
                    }
                    catch (COMException)
                    {
                        await Task.Delay(35);
                    }
                }
            }
            catch (Exception ex)
            {
                ErrorOccurred?.Invoke($"Failed to decode remote image: {ex.Message}");
            }
        });
    }

    public void MarkTextSuppressed(string text)
    {
        if (string.IsNullOrEmpty(text))
            return;

        MarkSuppressed(ComputeHash(Encoding.UTF8.GetBytes(text)));
    }

    public void SetWritingFlag(bool isWriting) => _isWritingClipboard = isWriting;

    public void UpdateLastProgrammaticSequence() => _lastProgrammaticSeq = GetClipboardSequenceNumber();

    private void MarkSuppressed(string hash)
    {
        _suppressedHash = hash;
        _suppressedUntilUtc = DateTime.UtcNow.AddSeconds(5);
        _deduplicator.SuppressEcho(hash);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_CLIPBOARDUPDATE && !_isPaused && !_disposed)
        {
            if (_isWritingClipboard)
            {
                handled = true;
                return IntPtr.Zero;
            }

            uint seq = GetClipboardSequenceNumber();
            if (seq != 0 && seq == _lastProgrammaticSeq)
            {
                handled = true;
                return IntPtr.Zero;
            }

            _ = ProcessClipboardUpdateAsync(seq);
            handled = true;
        }
        return IntPtr.Zero;
    }

    private async Task ProcessClipboardUpdateAsync(uint triggerSeq)
    {
        // Brief yield so the source app finishes populating clipboard formats
        await Task.Delay(25);

        for (int attempt = 0; attempt < MaxClipboardRetries; attempt++)
        {
            if (_disposed || _isPaused)
                return;

            try
            {
                if (triggerSeq != 0 && triggerSeq == _lastProgrammaticSeq)
                    return;

                if (Clipboard.ContainsText())
                {
                    string text = Clipboard.GetText();
                    if (string.IsNullOrEmpty(text))
                        return;

                    string hash = ComputeHash(Encoding.UTF8.GetBytes(text));
                    if (IsSuppressedOrDuplicate(hash))
                        return;

                    RememberLocalBroadcast(hash);
                    string msgId = Guid.NewGuid().ToString("N");
                    _deduplicator.RecordLocalCopy(msgId, hash);
                    var packet = new ClipPacket
                    {
                        Type = "text",
                        Id = msgId,
                        MsgId = msgId,
                        Text = text,
                        Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        DeviceName = Environment.MachineName
                    };
                    string serializedJson = packet.ToJson();
                    TextPacketCopied?.Invoke(packet, serializedJson);
                    return;
                }

                if (Clipboard.ContainsImage() || Clipboard.ContainsData("PNG"))
                {
                    var (pngBytes, width, height) = TryReadClipboardPng();
                    if (pngBytes is null || pngBytes.Length == 0 || pngBytes.Length > MaxImageBytes)
                        return;

                    string hash = ComputeHash(pngBytes);
                    if (IsSuppressedOrDuplicate(hash))
                        return;

                    RememberLocalBroadcast(hash);
                    _deduplicator.RecordLocalCopy(Guid.NewGuid().ToString("N"), hash);
                    ImageCopied?.Invoke(pngBytes, width, height);
                    return;
                }

                return;
            }
            catch (COMException)
            {
                await Task.Delay(40);
            }
            catch (Exception ex)
            {
                ErrorOccurred?.Invoke($"Clipboard read error: {ex.Message}");
                return;
            }
        }
    }

    private static (byte[]? Bytes, int Width, int Height) TryReadClipboardPng()
    {
        // Fast path: Snipping Tool (Win+Shift+S) & Chromium write a direct "PNG" stream
        if (Clipboard.ContainsData("PNG") && Clipboard.GetData("PNG") is MemoryStream pngStream)
        {
            byte[] raw = pngStream.ToArray();
            if (raw.Length > 8)
            {
                int w = 0, h = 0;
                // PNG IHDR width/height at offsets 16..24 (big-endian)
                if (raw.Length >= 24 && raw[12] == 'I' && raw[13] == 'H' && raw[14] == 'D' && raw[15] == 'R')
                {
                    w = (raw[16] << 24) | (raw[17] << 16) | (raw[18] << 8) | raw[19];
                    h = (raw[20] << 24) | (raw[21] << 16) | (raw[22] << 8) | raw[23];
                }
                return (raw, w, h);
            }
        }

        if (Clipboard.ContainsImage())
        {
            BitmapSource? src = Clipboard.GetImage();
            if (src is null)
                return (null, 0, 0);

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(src));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            return (ms.ToArray(), src.PixelWidth, src.PixelHeight);
        }

        return (null, 0, 0);
    }

    private bool IsSuppressedOrDuplicate(string hash)
    {
        if (_deduplicator.IsEchoSuppressed(hash))
            return true;

        DateTime now = DateTime.UtcNow;

        if (_suppressedHash == hash && now <= _suppressedUntilUtc)
            return true;

        // Deduplicate rapid double WM_CLIPBOARDUPDATE events fired by Windows/Snipping Tool
        if (_lastLocalHash == hash && (now - _lastLocalTimeUtc).TotalMilliseconds < 750)
            return true;

        return false;
    }

    private void RememberLocalBroadcast(string hash)
    {
        _lastLocalHash = hash;
        _lastLocalTimeUtc = DateTime.UtcNow;
    }

    private static string ComputeHash(byte[] data)
    {
        byte[] digest = SHA256.HashData(data);
        return Convert.ToHexString(digest);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_hwndSource is not null)
        {
            RemoveClipboardFormatListener(_hwndSource.Handle);
            _hwndSource.RemoveHook(WndProc);
            _hwndSource.Dispose();
            _hwndSource = null;
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();
}
