using System.Buffers;
using TerraScale.Engine;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Edge.Cache;

public sealed record AppCacheOptions
{
    public const long DefaultMaxServerBytes = 128L * 1024 * 1024;
    public const long DefaultMaxAppBytes = 16L * 1024 * 1024;
    public const int DefaultMaxEntryBytes = 2 * 1024 * 1024;
    public const int DefaultMaxEntriesPerApp = 4_096;
    public const int DefaultMaxVariantsPerKey = 16;
    public const int DefaultMaxTagsPerEntry = 32;
    public const int DefaultMaxTagLength = 128;
    public const int DefaultMaxPathLength = 1_024;
    public const int DefaultMaxQueryLength = 2_048;
    public const int DefaultMaxVaryValueLength = 128;
    public const int DefaultMaxTenantLength = 128;
    public const int DefaultMaxPurgeItems = 256;
    public const int DefaultMaxInboundBodyBytes = 256 * 1024;
    public const int DefaultMaxBatchMessages = 128;
    public const int DefaultPeerQueueCapacity = 512;

    public long MaxServerBytes { get; init; } = DefaultMaxServerBytes;
    public long MaxAppBytes { get; init; } = DefaultMaxAppBytes;
    public int MaxEntryBytes { get; init; } = DefaultMaxEntryBytes;
    public int MaxEntriesPerApp { get; init; } = DefaultMaxEntriesPerApp;
    public int MaxVariantsPerKey { get; init; } = DefaultMaxVariantsPerKey;
    public int MaxTagsPerEntry { get; init; } = DefaultMaxTagsPerEntry;
    public int MaxTagLength { get; init; } = DefaultMaxTagLength;
    public int MaxPathLength { get; init; } = DefaultMaxPathLength;
    public int MaxQueryLength { get; init; } = DefaultMaxQueryLength;
    public int MaxVaryValueLength { get; init; } = DefaultMaxVaryValueLength;
    public int MaxPurgeItems { get; init; } = DefaultMaxPurgeItems;
    public TimeSpan MaxSingleFlightWait { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan MaxLeaderLease { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan StaleRetryBackoff { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan MaxSMaxAge { get; init; } = TimeSpan.FromDays(7);
    public TimeSpan MaxStaleWhileRevalidate { get; init; } = TimeSpan.FromDays(1);
    public int MaxInboundBodyBytes { get; init; } = DefaultMaxInboundBodyBytes;
    public int MaxBatchMessages { get; init; } = DefaultMaxBatchMessages;
    public int PeerQueueCapacity { get; init; } = DefaultPeerQueueCapacity;
    public TimeSpan PeerBatchDelay { get; init; } = TimeSpan.FromMilliseconds(10);
    public TimeSpan PeerRequestTimeout { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan PeerConnectTimeout { get; init; } = TimeSpan.FromMilliseconds(1_000);
    public TimeSpan DeadPeerBackoffInitial { get; init; } = TimeSpan.FromMilliseconds(250);
    public TimeSpan DeadPeerBackoffMax { get; init; } = TimeSpan.FromSeconds(5);
}

public sealed record AppCacheMetricsSnapshot(
    long Hits,
    long StaleHits,
    long StaleRefreshes,
    long StaleRefreshFailures,
    long NotModifiedHits,
    long Misses,
    long Bypasses,
    long Stored,
    long StoreRejected,
    long Evictions,
    long SingleFlightCoalesced,
    long SingleFlightTimeouts,
    long PurgedLocalEntries,
    long PurgedRemoteEntries,
    long PurgeCommandsLocal,
    long PurgeCommandsRemote,
    long RelayEnqueued,
    long RelayBatchesSent,
    long RelayMessagesSent,
    long RelaySendFailures,
    long RelayDroppedOldest,
    long RelayIgnoredUnknownApp,
    long RelayIgnoredLoop,
    long RelayRejectedInvalid);

public sealed class AppCacheMetrics
{
    private long _hits;
    private long _staleHits;
    private long _staleRefreshes;
    private long _staleRefreshFailures;
    private long _notModifiedHits;
    private long _misses;
    private long _bypasses;
    private long _stored;
    private long _storeRejected;
    private long _evictions;
    private long _singleFlightCoalesced;
    private long _singleFlightTimeouts;
    private long _purgedLocalEntries;
    private long _purgedRemoteEntries;
    private long _purgeCommandsLocal;
    private long _purgeCommandsRemote;
    private long _relayEnqueued;
    private long _relayBatchesSent;
    private long _relayMessagesSent;
    private long _relaySendFailures;
    private long _relayDroppedOldest;
    private long _relayIgnoredUnknownApp;
    private long _relayIgnoredLoop;
    private long _relayRejectedInvalid;

    public void Hit() => Interlocked.Increment(ref _hits);
    public void StaleHit() => Interlocked.Increment(ref _staleHits);
    public void StaleRefresh() => Interlocked.Increment(ref _staleRefreshes);
    public void StaleRefreshFailure() => Interlocked.Increment(ref _staleRefreshFailures);
    public void NotModifiedHit() => Interlocked.Increment(ref _notModifiedHits);
    public void Miss() => Interlocked.Increment(ref _misses);
    public void Bypass() => Interlocked.Increment(ref _bypasses);
    public void Stored() => Interlocked.Increment(ref _stored);
    public void StoreRejected() => Interlocked.Increment(ref _storeRejected);
    public void Evicted() => Interlocked.Increment(ref _evictions);
    public void SingleFlightCoalesced() => Interlocked.Increment(ref _singleFlightCoalesced);
    public void SingleFlightTimeout() => Interlocked.Increment(ref _singleFlightTimeouts);
    public void PurgedLocal(int entries)
    {
        Interlocked.Increment(ref _purgeCommandsLocal);
        if (entries > 0)
        {
            Interlocked.Add(ref _purgedLocalEntries, entries);
        }
    }

    public void PurgedRemote(int entries)
    {
        Interlocked.Increment(ref _purgeCommandsRemote);
        if (entries > 0)
        {
            Interlocked.Add(ref _purgedRemoteEntries, entries);
        }
    }

    public void RelayEnqueued() => Interlocked.Increment(ref _relayEnqueued);
    public void RelayBatchSent(int count)
    {
        Interlocked.Increment(ref _relayBatchesSent);
        if (count > 0)
        {
            Interlocked.Add(ref _relayMessagesSent, count);
        }
    }

    public void RelaySendFailure() => Interlocked.Increment(ref _relaySendFailures);
    public void RelayDroppedOldest() => Interlocked.Increment(ref _relayDroppedOldest);
    public void RelayIgnoredUnknownApp() => Interlocked.Increment(ref _relayIgnoredUnknownApp);
    public void RelayIgnoredLoop() => Interlocked.Increment(ref _relayIgnoredLoop);
    public void RelayRejectedInvalid() => Interlocked.Increment(ref _relayRejectedInvalid);

    public AppCacheMetricsSnapshot Snapshot() => new(
        Interlocked.Read(ref _hits),
        Interlocked.Read(ref _staleHits),
        Interlocked.Read(ref _staleRefreshes),
        Interlocked.Read(ref _staleRefreshFailures),
        Interlocked.Read(ref _notModifiedHits),
        Interlocked.Read(ref _misses),
        Interlocked.Read(ref _bypasses),
        Interlocked.Read(ref _stored),
        Interlocked.Read(ref _storeRejected),
        Interlocked.Read(ref _evictions),
        Interlocked.Read(ref _singleFlightCoalesced),
        Interlocked.Read(ref _singleFlightTimeouts),
        Interlocked.Read(ref _purgedLocalEntries),
        Interlocked.Read(ref _purgedRemoteEntries),
        Interlocked.Read(ref _purgeCommandsLocal),
        Interlocked.Read(ref _purgeCommandsRemote),
        Interlocked.Read(ref _relayEnqueued),
        Interlocked.Read(ref _relayBatchesSent),
        Interlocked.Read(ref _relayMessagesSent),
        Interlocked.Read(ref _relaySendFailures),
        Interlocked.Read(ref _relayDroppedOldest),
        Interlocked.Read(ref _relayIgnoredUnknownApp),
        Interlocked.Read(ref _relayIgnoredLoop),
        Interlocked.Read(ref _relayRejectedInvalid));
}

public readonly record struct AppCachePurged(int Entries, int Tags, int Paths);
public readonly record struct AppCachePurgeRejected(string Code, string Message);
public readonly union AppCachePurgeOutcome(AppCachePurged, AppCachePurgeRejected);

internal static class AppCacheValidation
{
    private static readonly SearchValues<char> TagChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789._:/-");

    public static bool IsValidAppKey(AppKey? key) =>
        key is not null
        && Identifiers.IsValidDocumentId(key.ProjectId)
        && AppOrigins.IsValidName(key.Name);

    public static bool IsValidTag(string? tag, int maxLength) =>
        tag is { Length: >= 1 }
        && tag.Length <= maxLength
        && !tag.AsSpan().ContainsAnyExcept(TagChars);

    public static bool IsValidTenant(string? tenant)
    {
        if (string.IsNullOrWhiteSpace(tenant) || tenant.Length > AppCacheOptions.DefaultMaxTenantLength)
        {
            return false;
        }

        for (var i = 0; i < tenant.Length; i++)
        {
            if (char.IsControl(tenant[i]) || char.IsWhiteSpace(tenant[i]))
            {
                return false;
            }
        }

        return true;
    }

    public static bool TryNormalizePurgePath(string? raw, int maxLength, out string normalized, out bool isPrefix)
    {
        normalized = string.Empty;
        isPrefix = false;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.Length > maxLength || trimmed[0] != '/')
        {
            return false;
        }

        for (var i = 0; i < trimmed.Length; i++)
        {
            var ch = trimmed[i];
            if (char.IsControl(ch) || ch is '?' or '#' or '\\')
            {
                return false;
            }
        }

        if (trimmed.Contains("/../", StringComparison.Ordinal)
            || trimmed.EndsWith("/..", StringComparison.Ordinal)
            || trimmed.Contains("/./", StringComparison.Ordinal)
            || trimmed.EndsWith("/.", StringComparison.Ordinal))
        {
            return false;
        }

        if (trimmed.EndsWith("/*", StringComparison.Ordinal))
        {
            isPrefix = true;
            var prefix = trimmed[..^1];
            if (prefix.Contains('*'))
            {
                return false;
            }

            normalized = prefix;
            return true;
        }

        if (trimmed.Contains('*'))
        {
            return false;
        }

        normalized = trimmed;
        return true;
    }

    public static string NormalizeHost(string? host) =>
        string.IsNullOrWhiteSpace(host) ? string.Empty : host.Trim().TrimEnd('.').ToLowerInvariant();

    public static string NormalizeMount(string? mount)
    {
        if (string.IsNullOrWhiteSpace(mount))
        {
            return string.Empty;
        }

        var trimmed = mount.Trim();
        if (trimmed == "/")
        {
            return string.Empty;
        }

        if (trimmed[0] != '/')
        {
            trimmed = "/" + trimmed;
        }

        return trimmed.TrimEnd('/');
    }

    public static string NormalizePath(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return "/";
        }

        return path[0] == '/' ? path : "/" + path;
    }
}
