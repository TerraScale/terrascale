using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TerraScale.Server.Infrastructure;

[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "Domain name for the debounced Cloudflare cache-tag purge queue.")]
public sealed partial class CloudflarePurgeQueue(
    ServerConfig config,
    IHttpClientFactory httpClientFactory,
    TimeProvider timeProvider,
    ILogger<CloudflarePurgeQueue> logger) : BackgroundService
{
    public const string HttpClientName = "TerraScale.Cloudflare.Purge";
    public const int MaxTagsPerRequest = 100;
    public static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(250);

    private const int MaxPendingTags = 100_000;
    private const int MaxPendingCollections = 10_000;
    private const int MaxOverflowDatabaseTags = 10_000;
    private const int MaxDocumentIdsPerCollection = 8;
    private const int MaxRateLimitBackoffSeconds = 300;
    private const int MaxRetryAfterSeconds = 300;
    private const int MaxTransientRequeueAttempts = 6;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ShutdownFlushTimeout = TimeSpan.FromSeconds(5);

    private readonly record struct CollectionPurgeKey(string ProjectId, string Database, string Collection);

    private sealed class CollectionPurgeState
    {
        public bool AllDocuments;
        public HashSet<string>? DocumentIds;
        public long EnqueuedAtUtcTicks;
    }

    private readonly record struct Purged;

    private readonly record struct PurgeRejected;

    private readonly record struct RetryPurge(TimeSpan? RetryAfter = null);

    private readonly record struct RateLimited(TimeSpan? RetryAfter = null);

    private readonly union PurgeOutcome(Purged, PurgeRejected, RetryPurge, RateLimited);

    private enum FlushAction { NextChunk, RequeueTags, CollapseAndRequeue }

    private readonly Lock _gate = new();
    private Dictionary<string, long> _pendingTags = new(StringComparer.Ordinal);
    private Dictionary<string, long> _overflowDatabaseTags = new(StringComparer.Ordinal);
    private Dictionary<CollectionPurgeKey, CollectionPurgeState> _collections = [];
    private long _cooldownUntilUtcTicks;
    private int _rateLimitStreak;
    private int _transientFailureStreak;

    private long ExpiryCutoffTicks(long nowTicks)
    {
        var maxAgeTicks = TimeSpan.FromSeconds(Math.Max(1, config.ReadCdnTtlSeconds + config.ReadCdnSwrSeconds)).Ticks;
        return maxAgeTicks >= nowTicks ? long.MinValue : nowTicks - maxAgeTicks;
    }

    public void EnqueueTag(string tag)
    {
        if (!config.CloudflarePurgeEnabled || string.IsNullOrEmpty(tag))
        {
            return;
        }

        var nowTicks = timeProvider.GetUtcNow().UtcTicks;
        lock (_gate)
        {
            AddTagOrCoalesceLocked(tag, nowTicks);
        }
    }

    private void RequeueTags(string[] tags, long[] timestamps)
    {
        if (!config.CloudflarePurgeEnabled || tags.Length == 0)
        {
            return;
        }

        var cutoffTicks = ExpiryCutoffTicks(timeProvider.GetUtcNow().UtcTicks);
        lock (_gate)
        {
            for (var i = 0; i < tags.Length; i++)
            {
                var tag = tags[i];
                var enqueuedAtTicks = timestamps[i];
                if (string.IsNullOrEmpty(tag) || enqueuedAtTicks < cutoffTicks)
                {
                    continue;
                }

                AddTagOrCoalesceLocked(tag, enqueuedAtTicks);
            }
        }
    }

    private void CollapseAndRequeue(string[] tags, long[] timestamps)
    {
        if (!config.CloudflarePurgeEnabled)
        {
            return;
        }

        var cutoffTicks = ExpiryCutoffTicks(timeProvider.GetUtcNow().UtcTicks);
        lock (_gate)
        {
            var collapsed = new Dictionary<string, long>(StringComparer.Ordinal);
            for (var i = 0; i < tags.Length; i++)
            {
                AddCollapsed(collapsed, tags[i], timestamps[i], cutoffTicks);
            }

            foreach (var (tag, enqueuedAtTicks) in _pendingTags)
            {
                AddCollapsed(collapsed, tag, enqueuedAtTicks, cutoffTicks);
            }

            foreach (var (dbTag, enqueuedAtTicks) in _overflowDatabaseTags)
            {
                AddCollapsed(collapsed, dbTag, enqueuedAtTicks, cutoffTicks);
            }

            foreach (var (key, state) in _collections)
            {
                AddCollapsed(collapsed, ReadCacheHeaders.DatabaseTag(key.ProjectId, key.Database), state.EnqueuedAtUtcTicks, cutoffTicks);
            }

            _pendingTags.Clear();
            _overflowDatabaseTags.Clear();
            _collections.Clear();

            foreach (var (tag, enqueuedAtTicks) in collapsed)
            {
                AddTagOrCoalesceLocked(tag, enqueuedAtTicks);
            }
        }

        static void AddCollapsed(Dictionary<string, long> target, string tag, long enqueuedAtTicks, long cutoff)
        {
            if (string.IsNullOrEmpty(tag) || enqueuedAtTicks < cutoff)
            {
                return;
            }

            UpsertMax(target, TryExtractDatabaseTag(tag) ?? tag, enqueuedAtTicks);
        }
    }

    private void AddTagOrCoalesceLocked(string tag, long enqueuedAtTicks)
    {
        if (TryUpsertLimited(_pendingTags, tag, enqueuedAtTicks, MaxPendingTags))
        {
            return;
        }

        if (TryExtractDatabaseTag(tag) is { } dbTag)
        {
            TryUpsertLimited(_overflowDatabaseTags, dbTag, enqueuedAtTicks, MaxOverflowDatabaseTags);
        }
    }

    private void AddCoarseDatabaseTagLocked(string projectId, string database, long enqueuedAtTicks)
    {
        var dbTag = ReadCacheHeaders.DatabaseTag(projectId, database);
        if (!TryUpsertLimited(_pendingTags, dbTag, enqueuedAtTicks, MaxPendingTags))
        {
            TryUpsertLimited(_overflowDatabaseTags, dbTag, enqueuedAtTicks, MaxOverflowDatabaseTags);
        }
    }

    private static bool TryUpsertLimited(Dictionary<string, long> map, string key, long ticks, int limit)
    {
        if (map.TryGetValue(key, out var existing))
        {
            if (ticks > existing)
            {
                map[key] = ticks;
            }

            return true;
        }

        if (map.Count >= limit)
        {
            return false;
        }

        map[key] = ticks;
        return true;
    }

    private static void UpsertMax(Dictionary<string, long> map, string key, long ticks)
    {
        if (!map.TryGetValue(key, out var existing) || ticks > existing)
        {
            map[key] = ticks;
        }
    }

    private static string? TryExtractDatabaseTag(string tag)
    {
        var firstColon = tag.IndexOf(':');
        if (firstColon <= 0)
        {
            return null;
        }

        var prefix = tag.AsSpan(0, firstColon);
        if (prefix.SequenceEqual("db"))
        {
            return tag;
        }

        if (!prefix.SequenceEqual("col")
            && !prefix.SequenceEqual("docs")
            && !prefix.SequenceEqual("doc")
            && !prefix.SequenceEqual("del"))
        {
            return null;
        }

        var secondColon = tag.IndexOf(':', firstColon + 1);
        if (secondColon <= firstColon + 1)
        {
            return null;
        }

        var thirdColon = tag.IndexOf(':', secondColon + 1);
        var dbSegmentEnd = thirdColon > secondColon + 1 ? thirdColon : tag.Length;
        if (dbSegmentEnd <= secondColon + 1)
        {
            return null;
        }

        return string.Concat("db:", tag.AsSpan(firstColon + 1, dbSegmentEnd - firstColon - 1));
    }

    private CollectionPurgeState? GetOrAddCollectionLocked(string projectId, string database, string collection, long nowTicks)
    {
        var key = new CollectionPurgeKey(projectId, database, collection);
        if (_collections.TryGetValue(key, out var state))
        {
            if (nowTicks > state.EnqueuedAtUtcTicks)
            {
                state.EnqueuedAtUtcTicks = nowTicks;
            }

            return state;
        }

        if (_collections.Count >= MaxPendingCollections)
        {
            AddCoarseDatabaseTagLocked(projectId, database, nowTicks);
            return null;
        }

        state = new CollectionPurgeState { EnqueuedAtUtcTicks = nowTicks };
        _collections[key] = state;
        return state;
    }

    public void EnqueueCreatedDocument(string projectId, string database, string collection)
    {
        if (!config.CloudflarePurgeEnabled || PlatformIdentity.IsProtectedDatabase(projectId, database))
        {
            return;
        }

        var nowTicks = timeProvider.GetUtcNow().UtcTicks;
        lock (_gate)
        {
            GetOrAddCollectionLocked(projectId, database, collection, nowTicks);
        }
    }

    public void EnqueueDocument(string projectId, string database, string collection, string? documentId)
    {
        if (!config.CloudflarePurgeEnabled || PlatformIdentity.IsProtectedDatabase(projectId, database))
        {
            return;
        }

        if (documentId is not { Length: > 0 })
        {
            EnqueueCollection(projectId, database, collection);
            return;
        }

        var nowTicks = timeProvider.GetUtcNow().UtcTicks;
        lock (_gate)
        {
            if (GetOrAddCollectionLocked(projectId, database, collection, nowTicks) is not { AllDocuments: false } state)
            {
                return;
            }

            var ids = state.DocumentIds ??= new HashSet<string>(StringComparer.Ordinal);
            if (ids.Contains(documentId))
            {
                return;
            }

            if (ids.Count >= MaxDocumentIdsPerCollection)
            {
                state.AllDocuments = true;
                state.DocumentIds = null;
                return;
            }

            ids.Add(documentId);
        }
    }

    public void EnqueueCollection(string projectId, string database, string collection)
    {
        if (!config.CloudflarePurgeEnabled || PlatformIdentity.IsProtectedDatabase(projectId, database))
        {
            return;
        }

        var nowTicks = timeProvider.GetUtcNow().UtcTicks;
        lock (_gate)
        {
            if (GetOrAddCollectionLocked(projectId, database, collection, nowTicks) is { AllDocuments: false } state)
            {
                state.AllDocuments = true;
                state.DocumentIds = null;
            }
        }
    }

    public void EnqueueDatabase(string projectId, string database)
    {
        if (!config.CloudflarePurgeEnabled || PlatformIdentity.IsProtectedDatabase(projectId, database))
        {
            return;
        }

        EnqueueTag(ReadCacheHeaders.DatabaseTag(projectId, database));
    }

    public async Task FlushAsync(CancellationToken cancellationToken)
    {
        if (!config.CloudflarePurgeEnabled)
        {
            return;
        }

        var nowTicks = timeProvider.GetUtcNow().UtcTicks;
        if (nowTicks < Volatile.Read(ref _cooldownUntilUtcTicks))
        {
            return;
        }

        var (tags, timestamps) = TakeNextChunk(nowTicks);
        if (tags.Length == 0)
        {
            return;
        }

        try
        {
            var action = await SendChunkAsync(tags, cancellationToken);
            if (action == FlushAction.CollapseAndRequeue)
            {
                CollapseAndRequeue(tags, timestamps);
            }
            else if (action == FlushAction.RequeueTags)
            {
                RequeueTags(tags, timestamps);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            RequeueTags(tags, timestamps);
            throw;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!config.CloudflarePurgeEnabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(FlushInterval, timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await FlushAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        if (!config.CloudflarePurgeEnabled)
        {
            return;
        }

        using var timeout = new CancellationTokenSource(ShutdownFlushTimeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            await FlushAsync(linked.Token);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            LogShutdownFlushTimedOut(logger);
        }
    }

    private (string[] Tags, long[] Timestamps) TakeNextChunk(long nowTicks)
    {
        var cutoffTicks = ExpiryCutoffTicks(nowTicks);
        Dictionary<string, long>? selected = null;
        lock (_gate)
        {
            if (_pendingTags.Count == 0 && _overflowDatabaseTags.Count == 0 && _collections.Count == 0)
            {
                return ([], []);
            }

            PruneExpiredLocked(cutoffTicks);
            if (_pendingTags.Count == 0 && _overflowDatabaseTags.Count == 0 && _collections.Count == 0)
            {
                return ([], []);
            }

            selected = new Dictionary<string, long>(StringComparer.Ordinal);
            TakeFromDictionaryLocked(_overflowDatabaseTags, selected);
            TakeFromDictionaryLocked(_pendingTags, selected);

            if (selected.Count < MaxTagsPerRequest && _collections.Count > 0)
            {
                var keysToRemove = new List<CollectionPurgeKey>();
                foreach (var (key, state) in _collections)
                {
                    if (selected.Count >= MaxTagsPerRequest)
                    {
                        break;
                    }

                    keysToRemove.Add(key);
                    AddOrDefer(ReadCacheHeaders.CollectionTag(key.ProjectId, key.Database, key.Collection), state.EnqueuedAtUtcTicks);
                    if (state.AllDocuments)
                    {
                        AddOrDefer(ReadCacheHeaders.AllDocumentsTag(key.ProjectId, key.Database, key.Collection), state.EnqueuedAtUtcTicks);
                    }
                    else if (state.DocumentIds is { Count: > 0 } ids)
                    {
                        foreach (var id in ids)
                        {
                            AddOrDefer(ReadCacheHeaders.DocumentTag(key.ProjectId, key.Database, key.Collection, id), state.EnqueuedAtUtcTicks);
                        }
                    }
                }

                for (var i = 0; i < keysToRemove.Count; i++)
                {
                    _collections.Remove(keysToRemove[i]);
                }

                void AddOrDefer(string tag, long enqueuedAtTicks)
                {
                    if (selected.TryGetValue(tag, out var existing))
                    {
                        if (enqueuedAtTicks > existing)
                        {
                            selected[tag] = enqueuedAtTicks;
                        }

                        return;
                    }

                    if (selected.Count < MaxTagsPerRequest)
                    {
                        selected[tag] = enqueuedAtTicks;
                        return;
                    }

                    AddTagOrCoalesceLocked(tag, enqueuedAtTicks);
                }
            }
        }

        if (selected.Count == 0)
        {
            return ([], []);
        }

        var tags = new string[selected.Count];
        var timestamps = new long[selected.Count];
        var index = 0;
        foreach (var (tag, enqueuedAtTicks) in selected)
        {
            tags[index] = tag;
            timestamps[index] = enqueuedAtTicks;
            index++;
        }

        return (tags, timestamps);
    }

    private void PruneExpiredLocked(long cutoffTicks)
    {
        PruneExpired(_pendingTags, static ticks => ticks, cutoffTicks);
        PruneExpired(_overflowDatabaseTags, static ticks => ticks, cutoffTicks);
        PruneExpired(_collections, static state => state.EnqueuedAtUtcTicks, cutoffTicks);

        static void PruneExpired<TKey, TValue>(Dictionary<TKey, TValue> map, Func<TValue, long> ticksOf, long cutoff)
            where TKey : notnull
        {
            if (map.Count == 0)
            {
                return;
            }

            List<TKey>? expired = null;
            foreach (var (key, value) in map)
            {
                if (ticksOf(value) < cutoff)
                {
                    expired ??= [];
                    expired.Add(key);
                }
            }

            if (expired is not null)
            {
                for (var i = 0; i < expired.Count; i++)
                {
                    map.Remove(expired[i]);
                }
            }
        }
    }

    private static void TakeFromDictionaryLocked(Dictionary<string, long> source, Dictionary<string, long> selected)
    {
        if (source.Count == 0 || selected.Count >= MaxTagsPerRequest)
        {
            return;
        }

        var removed = new List<string>(Math.Min(source.Count, MaxTagsPerRequest));
        foreach (var (tag, enqueuedAtTicks) in source)
        {
            if (selected.TryGetValue(tag, out var existing))
            {
                if (enqueuedAtTicks > existing)
                {
                    selected[tag] = enqueuedAtTicks;
                }

                removed.Add(tag);
                continue;
            }

            if (selected.Count >= MaxTagsPerRequest)
            {
                break;
            }

            selected[tag] = enqueuedAtTicks;
            removed.Add(tag);
        }

        for (var i = 0; i < removed.Count; i++)
        {
            source.Remove(removed[i]);
        }
    }

    private async ValueTask<FlushAction> SendChunkAsync(string[] tags, CancellationToken cancellationToken)
    {
        var outcome = await SendWithRetriesAsync(tags, cancellationToken);
        return outcome switch
        {
            Purged => ResetFailureStreaks(),
            RateLimited limited => PauseForRateLimit(limited.RetryAfter),
            RetryPurge retry => HandleTransientFailure(tags.Length, retry.RetryAfter),
            PurgeRejected => FlushAction.NextChunk,
        };

        FlushAction ResetFailureStreaks()
        {
            Volatile.Write(ref _rateLimitStreak, 0);
            Volatile.Write(ref _transientFailureStreak, 0);
            return FlushAction.NextChunk;
        }

        FlushAction PauseForRateLimit(TimeSpan? retryAfter)
        {
            ApplyCooldown(Interlocked.Increment(ref _rateLimitStreak), retryAfter);
            return FlushAction.CollapseAndRequeue;
        }

        FlushAction HandleTransientFailure(int tagCount, TimeSpan? retryAfter)
        {
            var streak = Interlocked.Increment(ref _transientFailureStreak);
            if (streak <= MaxTransientRequeueAttempts)
            {
                ApplyCooldown(streak, retryAfter);
                return FlushAction.RequeueTags;
            }

            LogPurgeChunkDropped(logger, tagCount, streak);
            Volatile.Write(ref _transientFailureStreak, 0);
            return FlushAction.NextChunk;
        }
    }

    private async ValueTask<PurgeOutcome> SendWithRetriesAsync(string[] tags, CancellationToken cancellationToken)
    {
        var started = timeProvider.GetTimestamp();
        var remaining = RequestTimeout;
        for (var attempt = 0; ; attempt++)
        {
            var outcome = await TrySendChunkAsync(tags, remaining, cancellationToken);
            var delay = outcome switch
            {
                RetryPurge retry when attempt < 2 => RetryDelay(attempt, retry.RetryAfter),
                Purged or RateLimited or PurgeRejected or RetryPurge => (TimeSpan?)null,
            };
            if (delay is null || delay > RequestTimeout - timeProvider.GetElapsedTime(started))
            {
                return outcome;
            }

            await Task.Delay(delay.Value, timeProvider, cancellationToken);
            remaining = RequestTimeout - timeProvider.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
            {
                return outcome;
            }
        }

        static TimeSpan RetryDelay(int attempt, TimeSpan? hint)
        {
            var delay = attempt == 0 ? FlushInterval : TimeSpan.FromSeconds(1);
            return hint > delay ? hint.Value : delay;
        }
    }

    private void ApplyCooldown(int streak, TimeSpan? retryAfter)
    {
        var shift = Math.Min(streak, 9);
        var backoffSeconds = Math.Min(MaxRateLimitBackoffSeconds, 1 << shift);
        var delay = TimeSpan.FromSeconds(backoffSeconds);
        if (retryAfter is { } hint && hint > delay)
        {
            var maxHint = TimeSpan.FromSeconds(MaxRetryAfterSeconds);
            delay = hint > maxHint ? maxHint : hint;
        }

        var jitter = 0.8 + (Random.Shared.NextDouble() * 0.4);
        var jitteredDelay = TimeSpan.FromTicks((long)(delay.Ticks * jitter));
        var untilTicks = (timeProvider.GetUtcNow() + jitteredDelay).UtcTicks;
        Volatile.Write(ref _cooldownUntilUtcTicks, untilTicks);
    }

    private async ValueTask<PurgeOutcome> TrySendChunkAsync(string[] tags, TimeSpan remaining, CancellationToken cancellationToken)
    {
        if (config.CloudflareZoneId is not { Length: > 0 } zoneId
            || config.CloudflarePurgeToken is not { Length: > 0 } purgeToken)
        {
            return new PurgeRejected();
        }

        var endpoint = $"{config.CloudflarePurgeApiBaseUrl.TrimEnd('/')}/zones/{Uri.EscapeDataString(zoneId)}/purge_cache";
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", purgeToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new PurgeTagsPayload(tags), ServerJson.Options));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        request.Content = content;

        using var timeout = new CancellationTokenSource(remaining, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var client = httpClientFactory.CreateClient(HttpClientName);
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            if (response.IsSuccessStatusCode)
            {
                return new Purged();
            }

            LogPurgeStatusFailed(logger, (int)response.StatusCode, tags.Length);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var hint = response.Headers.RetryAfter;
                return new RateLimited(hint?.Delta ?? (hint?.Date - timeProvider.GetUtcNow()));
            }

            if (response.StatusCode == HttpStatusCode.RequestTimeout
                || (int)response.StatusCode >= StatusCodes.Status500InternalServerError)
            {
                var hint = response.Headers.RetryAfter;
                return new RetryPurge(hint?.Delta ?? (hint?.Date - timeProvider.GetUtcNow()));
            }

            return new PurgeRejected();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            LogPurgeTimedOut(logger, tags.Length);
            return new RetryPurge();
        }
        catch (HttpRequestException exception)
        {
            LogPurgeRequestFailed(logger, tags.Length, exception.Message);
            return new RetryPurge();
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            LogPurgeUnexpectedFailure(logger, tags.Length, exception);
            return new PurgeRejected();
        }
    }

    private sealed record PurgeTagsPayload([property: JsonPropertyName("tags")] string[] Tags);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cloudflare cache purge returned HTTP {StatusCode} for {TagCount} tag(s)")]
    private static partial void LogPurgeStatusFailed(ILogger logger, int statusCode, int tagCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cloudflare cache purge timed out for {TagCount} tag(s)")]
    private static partial void LogPurgeTimedOut(ILogger logger, int tagCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cloudflare cache purge request failed for {TagCount} tag(s): {Reason}")]
    private static partial void LogPurgeRequestFailed(ILogger logger, int tagCount, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Cloudflare cache purge crashed for {TagCount} tag(s)")]
    private static partial void LogPurgeUnexpectedFailure(ILogger logger, int tagCount, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cloudflare cache purge shutdown flush ran out of time")]
    private static partial void LogShutdownFlushTimedOut(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "Cloudflare cache purge dropped {TagCount} tag(s) after {Attempts} consecutive transient failures")]
    private static partial void LogPurgeChunkDropped(ILogger logger, int tagCount, int attempts);
}
