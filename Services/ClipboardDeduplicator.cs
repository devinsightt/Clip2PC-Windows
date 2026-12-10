using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Clip2PC.Services;

/// <summary>
/// Thread-safe anti-loop and echo suppression tracker using a 5-second sliding TTL
/// for message IDs and SHA-256 content fingerprints (UTF-8 text and image bytes).
/// </summary>
public sealed class ClipboardDeduplicator
{
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(5);

    private readonly TimeSpan _ttl;
    private readonly ConcurrentDictionary<string, DateTime> _seenMsgIds = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTime> _seenFingerprints = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTime> _suppressedEchoFingerprints = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public ClipboardDeduplicator(TimeSpan? ttl = null)
    {
        _ttl = ttl ?? DefaultTtl;
    }

    public static string ComputeTextFingerprint(string text) =>
        ComputeBytesFingerprint(Encoding.UTF8.GetBytes(text));

    public static string ComputeBytesFingerprint(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data));

    public void SuppressTextEcho(string text, DateTime? utcNow = null)
    {
        if (string.IsNullOrEmpty(text))
            return;

        SuppressEcho(ComputeTextFingerprint(text), utcNow);
    }

    public void SuppressBytesEcho(byte[] data, DateTime? utcNow = null)
    {
        if (data.Length == 0)
            return;

        SuppressEcho(ComputeBytesFingerprint(data), utcNow);
    }

    public void SuppressEcho(string fingerprint, DateTime? utcNow = null)
    {
        if (string.IsNullOrEmpty(fingerprint))
            return;

        DateTime now = utcNow ?? DateTime.UtcNow;
        DateTime expiry = now + _ttl;

        lock (_gate)
        {
            PruneExpiredLocked(now);
            _suppressedEchoFingerprints[fingerprint] = expiry;
            _seenFingerprints[fingerprint] = expiry;
        }
    }

    public bool IsEchoSuppressed(string fingerprint, DateTime? utcNow = null)
    {
        if (string.IsNullOrEmpty(fingerprint))
            return false;

        DateTime now = utcNow ?? DateTime.UtcNow;
        lock (_gate)
        {
            PruneExpiredLocked(now);
            return _suppressedEchoFingerprints.TryGetValue(fingerprint, out DateTime expiry) && now <= expiry;
        }
    }

    public void RecordLocalCopy(string? msgId, string fingerprint, DateTime? utcNow = null)
    {
        DateTime now = utcNow ?? DateTime.UtcNow;
        DateTime expiry = now + _ttl;

        lock (_gate)
        {
            PruneExpiredLocked(now);
            if (!string.IsNullOrEmpty(msgId))
                _seenMsgIds[msgId] = expiry;
            if (!string.IsNullOrEmpty(fingerprint))
                _seenFingerprints[fingerprint] = expiry;
        }
    }

    public bool TryAcceptIncoming(string? msgId, string fingerprint, DateTime? utcNow = null)
    {
        DateTime now = utcNow ?? DateTime.UtcNow;
        DateTime expiry = now + _ttl;

        lock (_gate)
        {
            PruneExpiredLocked(now);

            if (!string.IsNullOrEmpty(msgId) &&
                _seenMsgIds.TryGetValue(msgId, out DateTime idExpiry) &&
                now <= idExpiry)
            {
                return false;
            }

            if (!string.IsNullOrEmpty(fingerprint) &&
                _seenFingerprints.TryGetValue(fingerprint, out DateTime fpExpiry) &&
                now <= fpExpiry)
            {
                return false;
            }

            if (!string.IsNullOrEmpty(msgId))
                _seenMsgIds[msgId] = expiry;

            if (!string.IsNullOrEmpty(fingerprint))
                _seenFingerprints[fingerprint] = expiry;

            return true;
        }
    }

    private void PruneExpiredLocked(DateTime now)
    {
        foreach (var kvp in _seenMsgIds)
        {
            if (now > kvp.Value)
                _seenMsgIds.TryRemove(kvp.Key, out _);
        }

        foreach (var kvp in _seenFingerprints)
        {
            if (now > kvp.Value)
                _seenFingerprints.TryRemove(kvp.Key, out _);
        }

        foreach (var kvp in _suppressedEchoFingerprints)
        {
            if (now > kvp.Value)
                _suppressedEchoFingerprints.TryRemove(kvp.Key, out _);
        }
    }
}
