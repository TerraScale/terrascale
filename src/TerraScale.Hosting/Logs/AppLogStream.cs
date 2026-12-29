using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

namespace TerraScale.Hosting;

[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "Domain name for the bounded in-memory app log stream.")]
public sealed class AppLogStream(TimeProvider time, AppLogLimits? limits = null, Func<string, bool>? allowLog = null)
{
    public const int DefaultSubscriptionCapacity = 256;
    public const int MaxSubscriptionCapacity = 4096;
    private const int MaxErrorCodeLength = 48;
    private const int MaxMethodLength = 16;
    private const int EntryOverheadBytes = 64;
    private const int FieldOverheadBytes = 16;

    private readonly AppLogLimits bounds = ValidateLimits(limits ?? AppLogLimits.Default);
    private readonly Lock gate = new();
    private readonly Dictionary<string, AppBucket> apps = new(StringComparer.Ordinal);
    private readonly SortedSet<AppBucket> byCount = new(CountComparer.Instance);
    private readonly SortedSet<AppBucket> byBytes = new(BytesComparer.Instance);
    private readonly Dictionary<string, List<AppLogSubscription>> subscriptions = new(StringComparer.Ordinal);

    private long nextGeneration = 1;
    private long nextGlobalSequence = 1;
    private int totalEntries;
    private long totalBytes;
    private long callCount;
    private long guestLineCount;
    private long faultCount;
    private long evictedCount;
    private long droppedLines;

    private sealed record StoredEntry(long Sequence, long GlobalSequence, int Bytes, AppLogItem Item);

    private sealed class AppBucket(string appId, long generation)
    {
        public string AppId { get; } = appId;
        public long Generation { get; } = generation;
        public Queue<StoredEntry> Entries { get; } = new();
        public long Bytes { get; set; }
        public long NextSequence { get; set; } = 1;
        public long HeadGlobalSequence { get; set; }
        public long DroppedGuestLines { get; set; }
        public long FirstDrop { get; set; }
        public int Count => Entries.Count;
    }

    private sealed class CountComparer : IComparer<AppBucket>
    {
        public static readonly CountComparer Instance = new();

        public int Compare(AppBucket? x, AppBucket? y)
        {
            if (ReferenceEquals(x, y))
            {
                return 0;
            }

            if (x is null)
            {
                return -1;
            }

            if (y is null)
            {
                return 1;
            }

            var cmp = y.Count.CompareTo(x.Count);
            if (cmp != 0)
            {
                return cmp;
            }

            cmp = x.HeadGlobalSequence.CompareTo(y.HeadGlobalSequence);
            if (cmp != 0)
            {
                return cmp;
            }

            return StringComparer.Ordinal.Compare(x.AppId, y.AppId);
        }
    }

    private sealed class BytesComparer : IComparer<AppBucket>
    {
        public static readonly BytesComparer Instance = new();

        public int Compare(AppBucket? x, AppBucket? y)
        {
            if (ReferenceEquals(x, y))
            {
                return 0;
            }

            if (x is null)
            {
                return -1;
            }

            if (y is null)
            {
                return 1;
            }

            var cmp = y.Bytes.CompareTo(x.Bytes);
            if (cmp != 0)
            {
                return cmp;
            }

            cmp = x.HeadGlobalSequence.CompareTo(y.HeadGlobalSequence);
            if (cmp != 0)
            {
                return cmp;
            }

            return StringComparer.Ordinal.Compare(x.AppId, y.AppId);
        }
    }

    public AppLogLimits Limits => bounds;

    public AppLogStats Stats()
    {
        lock (gate)
        {
            return new AppLogStats(
                Interlocked.Read(ref callCount),
                Interlocked.Read(ref guestLineCount),
                Interlocked.Read(ref faultCount),
                evictedCount,
                Interlocked.Read(ref droppedLines),
                totalEntries,
                totalBytes,
                apps.Count);
        }
    }

    public bool RecordCall(
        AppKey key,
        string method,
        string path,
        int status,
        int durationMs,
        AppTrigger trigger,
        string version,
        string? errorCode = null,
        string? tenantId = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        var cleanMethod = SanitizeMethod(method);
        var cleanPath = SanitizePath(path);
        var cleanStatus = status is >= 100 and <= 599 ? status : 500;
        var cleanDuration = Math.Max(0, durationMs);
        var cleanVersion = AppOrigins.IsValidVersion(version) ? version : string.Empty;
        var cleanError = string.IsNullOrEmpty(errorCode) ? null : SanitizeErrorCode(errorCode);
        var at = time.GetUtcNow();
        var size = EstimateRequestBytes(cleanMethod, cleanPath, cleanVersion, cleanError);
        Interlocked.Increment(ref callCount);

        return Append(
            key.Id,
            size + (tenantId?.Length ?? 0) * 2,
            seq => new AppRequestLogEntry(seq, at, cleanMethod, cleanPath, cleanStatus, cleanDuration, trigger, cleanVersion, cleanError, tenantId));
    }

    public bool RecordFault(
        AppKey key,
        AppTrigger trigger,
        string version,
        string errorCode,
        int status = 502,
        int durationMs = 0,
        string method = "",
        string path = "",
        string? tenantId = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        var cleanMethod = string.IsNullOrEmpty(method) ? string.Empty : SanitizeMethod(method);
        var cleanPath = string.IsNullOrEmpty(path) ? string.Empty : SanitizePath(path);
        var cleanStatus = status is >= 100 and <= 599 ? status : 502;
        var cleanDuration = Math.Max(0, durationMs);
        var cleanVersion = AppOrigins.IsValidVersion(version) ? version : string.Empty;
        var cleanError = SanitizeErrorCode(errorCode);
        var at = time.GetUtcNow();
        var size = EstimateRequestBytes(cleanMethod, cleanPath, cleanVersion, cleanError);
        Interlocked.Increment(ref faultCount);

        return Append(
            key.Id,
            size + (tenantId?.Length ?? 0) * 2,
            seq => new AppRequestLogEntry(seq, at, cleanMethod, cleanPath, cleanStatus, cleanDuration, trigger, cleanVersion, cleanError, tenantId));
    }

    public bool RecordGuestLine(
        AppKey key,
        AppLogLevel level,
        string message,
        IReadOnlyDictionary<string, string>? fields,
        string invocationId,
        string version,
        string? tenantId = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        var cleanMessage = AppLogScrubber.SanitizeMessage(message ?? string.Empty);
        var cleanFields = AppLogScrubber.SanitizeFields(fields, out _);
        return RecordSanitizedGuestLine(key, level, cleanMessage, cleanFields, invocationId, version, tenantId);
    }

    internal bool RecordSanitizedGuestLine(
        AppKey key,
        AppLogLevel level,
        string cleanMessage,
        IReadOnlyDictionary<string, string>? cleanFields,
        string invocationId,
        string version,
        string? tenantId = null)
    {
        var dropped = allowLog is not null && !allowLog(key.ProjectId);
        long report = 0;
        lock (gate)
        {
            if (apps.TryGetValue(key.Id, out var bucket))
            {
                var now = time.GetTimestamp();
                if (bucket.DroppedGuestLines > 0 && time.GetElapsedTime(bucket.FirstDrop, now) >= TimeSpan.FromMinutes(1))
                {
                    report = bucket.DroppedGuestLines;
                    bucket.DroppedGuestLines = 0;
                }

                if (dropped && bucket.DroppedGuestLines++ == 0)
                {
                    bucket.FirstDrop = now;
                }
            }
        }

        if (report > 0)
        {
            var summary = string.Create(CultureInfo.InvariantCulture, $"{report} guest log lines dropped on this server because the rate limit was reached.");
            Append(key.Id, EstimateGuestBytes(summary, null, string.Empty, string.Empty),
                seq => new AppGuestLogEntry(seq, time.GetUtcNow(), AppLogLevel.Warn, summary, null, string.Empty, string.Empty));
        }

        if (dropped)
        {
            NoteDroppedGuestLine();
            return false;
        }

        var cleanInvocation = SanitizeInvocationId(invocationId);
        var cleanVersion = AppOrigins.IsValidVersion(version) ? version : string.Empty;
        var at = time.GetUtcNow();
        var size = EstimateGuestBytes(cleanMessage, cleanFields, cleanInvocation, cleanVersion);
        Interlocked.Increment(ref guestLineCount);

        return Append(
            key.Id,
            size + (tenantId?.Length ?? 0) * 2,
            seq => new AppGuestLogEntry(seq, at, level, cleanMessage, cleanFields, cleanInvocation, cleanVersion, tenantId));
    }

    internal void NoteDroppedGuestLine() => Interlocked.Increment(ref droppedLines);

    public AppLogReadResult Read(
        AppKey key,
        int limit,
        string? after = null,
        AppLogLevel? level = null,
        AppLogKind? kind = null,
        string? tenantId = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (limit < 1 || limit > bounds.MaxEntriesPerApp)
        {
            return HostingError.Invalid($"Use a limit from 1 to {bounds.MaxEntriesPerApp}.");
        }

        long cursorGen = 0;
        long cursorSeq = 0;
        var hasCursor = false;
        if (!string.IsNullOrEmpty(after))
        {
            if (!TryParseCursor(after, out cursorGen, out cursorSeq))
            {
                return HostingError.Invalid("The log cursor is invalid.");
            }

            hasCursor = true;
        }

        lock (gate)
        {
            if (!apps.TryGetValue(key.Id, out var bucket) || bucket.Count == 0)
            {
                return new AppLogStreamPage([], hasCursor ? after : null, false, 0, 0, 0, false);
            }

            var firstSeq = bucket.Entries.Peek().Sequence;
            long missed = 0;
            var gap = false;
            var minSeq = 0L;

            if (hasCursor)
            {
                if (cursorGen == bucket.Generation)
                {
                    minSeq = cursorSeq;
                    if (cursorSeq < firstSeq - 1)
                    {
                        missed = firstSeq - 1 - cursorSeq;
                        gap = true;
                    }
                }
                else
                {
                    minSeq = 0;
                    missed = Math.Max(0, firstSeq - 1);
                    gap = true;
                }
            }

            var items = new List<AppLogItem>(Math.Min(limit, bucket.Count));
            var lastScannedSeq = minSeq;
            var hasMore = false;

            foreach (var entry in bucket.Entries)
            {
                if (entry.Sequence <= minSeq)
                {
                    continue;
                }

                if (items.Count >= limit)
                {
                    hasMore = true;
                    break;
                }

                lastScannedSeq = entry.Sequence;
                if (Matches(entry.Item, level, kind, tenantId))
                {
                    items.Add(entry.Item);
                }
            }

            var nextCursor = lastScannedSeq > 0
                ? FormatCursor(bucket.Generation, lastScannedSeq)
                : hasCursor ? after : null;

            return new AppLogStreamPage(items, nextCursor, hasMore, bucket.Count, bucket.Bytes, missed, gap);
        }
    }

    public void Clear(AppKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (gate)
        {
            if (apps.Remove(key.Id, out var bucket))
            {
                Untrack(bucket);
                totalEntries -= bucket.Count;
                totalBytes -= bucket.Bytes;
            }
        }
    }

    public AppLogSubscription Subscribe(
        AppKey key,
        int capacity = DefaultSubscriptionCapacity,
        AppLogLevel? level = null,
        AppLogKind? kind = null,
        string? tenantId = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        var boundedCapacity = Math.Min(capacity, MaxSubscriptionCapacity);
        var subscription = new AppLogSubscription(key.Id, boundedCapacity, level, kind, tenantId, Unsubscribe);

        lock (gate)
        {
            if (!subscriptions.TryGetValue(key.Id, out var list))
            {
                list = [];
                subscriptions[key.Id] = list;
            }

            list.Add(subscription);
        }

        return subscription;
    }

    private void Unsubscribe(AppLogSubscription subscription)
    {
        lock (gate)
        {
            if (subscriptions.TryGetValue(subscription.AppId, out var list))
            {
                list.Remove(subscription);
                if (list.Count == 0)
                {
                    subscriptions.Remove(subscription.AppId);
                }
            }
        }
    }

    private bool Append(string appId, int entryBytes, Func<long, AppLogItem> factory)
    {
        if (entryBytes > bounds.MaxBytesPerApp || entryBytes > bounds.MaxTotalBytes)
        {
            return false;
        }

        lock (gate)
        {
            if (!apps.TryGetValue(appId, out var bucket))
            {
                bucket = new AppBucket(appId, nextGeneration++);
                apps[appId] = bucket;
            }
            else
            {
                Untrack(bucket);
            }

            var seq = bucket.NextSequence++;
            var globalSeq = nextGlobalSequence++;
            var item = factory(seq);
            bucket.Entries.Enqueue(new StoredEntry(seq, globalSeq, entryBytes, item));
            bucket.Bytes += entryBytes;
            bucket.HeadGlobalSequence = bucket.Entries.Peek().GlobalSequence;
            totalEntries++;
            totalBytes += entryBytes;

            while (bucket.Count > bounds.MaxEntriesPerApp || bucket.Bytes > bounds.MaxBytesPerApp)
            {
                var removed = bucket.Entries.Dequeue();
                bucket.Bytes -= removed.Bytes;
                totalEntries--;
                totalBytes -= removed.Bytes;
                evictedCount++;
            }

            if (bucket.Count > 0)
            {
                bucket.HeadGlobalSequence = bucket.Entries.Peek().GlobalSequence;
                Track(bucket);
            }
            else
            {
                apps.Remove(appId);
            }

            while (totalEntries > bounds.MaxTotalEntries && byCount.Min is { } heaviestCount)
            {
                EvictOne(heaviestCount);
            }

            while (totalBytes > bounds.MaxTotalBytes && byBytes.Min is { } heaviestBytes)
            {
                EvictOne(heaviestBytes);
            }

            if (subscriptions.TryGetValue(appId, out var list))
            {
                for (var i = 0; i < list.Count; i++)
                {
                    list[i].Publish(item);
                }
            }
        }

        return true;
    }

    private void EvictOne(AppBucket bucket)
    {
        Untrack(bucket);
        var removed = bucket.Entries.Dequeue();
        bucket.Bytes -= removed.Bytes;
        totalEntries--;
        totalBytes -= removed.Bytes;
        evictedCount++;

        if (bucket.Count > 0)
        {
            bucket.HeadGlobalSequence = bucket.Entries.Peek().GlobalSequence;
            Track(bucket);
        }
        else
        {
            apps.Remove(bucket.AppId);
        }
    }

    private void Track(AppBucket bucket)
    {
        byCount.Add(bucket);
        byBytes.Add(bucket);
    }

    private void Untrack(AppBucket bucket)
    {
        byCount.Remove(bucket);
        byBytes.Remove(bucket);
    }

    internal static bool Matches(AppLogItem item, AppLogLevel? level, AppLogKind? kind, string? tenantId) => item switch
    {
        AppRequestLogEntry request => kind is null or AppLogKind.Request && level is null
            && (tenantId is null || request.TenantId == tenantId),
        AppGuestLogEntry guest => kind is null or AppLogKind.Guest
            && (level is null || guest.Level >= level.Value)
            && (tenantId is null || guest.TenantId == tenantId),
    };

    private static string FormatCursor(long generation, long sequence) =>
        $"{generation.ToString(CultureInfo.InvariantCulture)}:{sequence.ToString(CultureInfo.InvariantCulture)}";

    private static bool TryParseCursor(string cursor, out long generation, out long sequence)
    {
        generation = 0;
        sequence = 0;
        var sep = cursor.IndexOf(':');
        if (sep <= 0 || sep >= cursor.Length - 1)
        {
            return false;
        }

        return long.TryParse(cursor.AsSpan(0, sep), NumberStyles.None, CultureInfo.InvariantCulture, out generation)
            && long.TryParse(cursor.AsSpan(sep + 1), NumberStyles.None, CultureInfo.InvariantCulture, out sequence)
            && generation > 0;
    }

    private static string SanitizeMethod(string? method)
    {
        if (string.IsNullOrWhiteSpace(method) || method.Length > MaxMethodLength)
        {
            return "OTHER";
        }

        Span<char> upper = stackalloc char[method.Length];
        for (var i = 0; i < method.Length; i++)
        {
            var c = method[i];
            if (!char.IsAsciiLetter(c))
            {
                return "OTHER";
            }

            upper[i] = char.ToUpperInvariant(c);
        }

        return new string(upper);
    }

    private static string SanitizePath(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return "/";
        }

        var cut = path.Length;
        var query = path.IndexOf('?');
        if (query >= 0 && query < cut)
        {
            cut = query;
        }

        var fragment = path.IndexOf('#');
        if (fragment >= 0 && fragment < cut)
        {
            cut = fragment;
        }

        var withoutQuery = cut == path.Length ? path : path[..cut];
        if (withoutQuery.Length == 0)
        {
            return "/";
        }

        return AppLogScrubber.EscapeAndTruncateUtf8(
            AppLogScrubber.ScrubText(withoutQuery),
            AppLogScrubber.MaxPathBytes);
    }

    private static string SanitizeErrorCode(string? code)
    {
        if (code is { Length: > 0 and <= MaxErrorCodeLength })
        {
            for (var i = 0; i < code.Length; i++)
            {
                var c = code[i];
                if (!char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '_')
                {
                    return "app_failed";
                }
            }

            return code;
        }

        return "app_failed";
    }

    private static string SanitizeInvocationId(string? id)
    {
        if (string.IsNullOrEmpty(id))
        {
            return string.Empty;
        }

        return AppLogScrubber.EscapeAndTruncateUtf8(id, 64);
    }

    private static int EstimateRequestBytes(string method, string path, string version, string? errorCode) =>
        EntryOverheadBytes
        + Encoding.UTF8.GetByteCount(method)
        + Encoding.UTF8.GetByteCount(path)
        + Encoding.UTF8.GetByteCount(version)
        + (errorCode is null ? 0 : Encoding.UTF8.GetByteCount(errorCode));

    private static int EstimateGuestBytes(
        string message,
        IReadOnlyDictionary<string, string>? fields,
        string invocationId,
        string version)
    {
        var bytes = EntryOverheadBytes
            + Encoding.UTF8.GetByteCount(message)
            + Encoding.UTF8.GetByteCount(invocationId)
            + Encoding.UTF8.GetByteCount(version);

        if (fields is not null)
        {
            foreach (var (k, v) in fields)
            {
                bytes += FieldOverheadBytes
                    + Encoding.UTF8.GetByteCount(k)
                    + Encoding.UTF8.GetByteCount(v);
            }
        }

        return bytes;
    }

    private static AppLogLimits ValidateLimits(AppLogLimits value)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentOutOfRangeException.ThrowIfLessThan(value.MaxEntriesPerApp, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(value.MaxBytesPerApp, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(value.MaxTotalEntries, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(value.MaxTotalBytes, 1);
        return value;
    }
}
