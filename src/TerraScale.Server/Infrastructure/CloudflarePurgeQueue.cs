using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using TerraScale.Server.Features.UserPools;

namespace TerraScale.Server.Infrastructure;

[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "Domain name for the debounced Cloudflare cache-tag purge queue.")]
public sealed partial class CloudflarePurgeQueue(
    ServerConfig config,
    IHttpClientFactory httpClientFactory,
    EdgeHandouts handouts,
    AuthCache authCache,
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
    private const int MaxRateLimitBackoffSeconds = 30;
    private const int MaxRetryAfterSeconds = 300;
    private const int MaxTransientRequeueAttempts = 6;
    private const long SecondPurgeMs = 2_000;
    private const long RequestPauseMs = 1_000;
    private const long RefusalReportMs = 60_000;
    private static readonly TimeSpan GatherDelay = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan StopRepeatDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ShutdownFlushTimeout = TimeSpan.FromSeconds(5);

    private readonly record struct CollectionPurgeKey(string ProjectId, string Database, string Collection);

    private sealed class CollectionPurgeState
    {
        public bool AllDocuments;
        public HashSet<string>? DocumentIds;
        public long SecondDueMs;
    }

    private readonly record struct Purged;

    private readonly record struct PurgeRejected;

    private readonly record struct RetryPurge(TimeSpan? RetryAfter = null);

    private readonly record struct RateLimited(TimeSpan? RetryAfter = null);

    private readonly union PurgeOutcome(Purged, PurgeRejected, RetryPurge, RateLimited);

    private enum FlushAction { NextChunk, RequeueRemainingTags }

    private readonly Lock _gate = new();
    private readonly HashSet<string> _pendingTags = new(StringComparer.Ordinal);
    private readonly HashSet<string> _overflowDatabaseTags = new(StringComparer.Ordinal);
    private readonly Dictionary<CollectionPurgeKey, CollectionPurgeState> _collections = [];
    private readonly Dictionary<string, long> _secondPurges = new(StringComparer.Ordinal);
    private TaskCompletionSource _firstWaits = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long? _waitingSinceMs;
    private long _pausedUntilMs;
    private int _refusals;
    private long _longestWaitMs;
    private long _nextRefusalReportMs;
    private long _cooldownUntilUtcTicks;
    private int _rateLimitStreak;
    private DateTimeOffset _latestRepeat;
    private int _transientFailureStreak;

    public bool NeverCached(string projectId, string database) =>
        PoolNames.IsPoolDatabase(database)
        || (authCache.FindDatabase(projectId, database) is { } known && EdgeCacheRules.NeverCached(known));

    public void EnqueueTag(string tag)
    {
        if (!config.CloudflarePurgeEnabled || string.IsNullOrEmpty(tag))
        {
            return;
        }

        lock (_gate)
        {
            NoteWaitingLocked();
            AddTagOrCoalesceLocked(tag);
            if (handouts.HandedOutWithin(SecondPurgeMs, tag))
            {
                AddSecondLocked(tag, handouts.NowMs + SecondPurgeMs);
            }
        }
    }

    private void NoteWaitingLocked()
    {
        if (_waitingSinceMs is null)
        {
            _waitingSinceMs = handouts.NowMs;
            _firstWaits.TrySetResult();
        }
    }

    private async Task WaitForWorkAsync(CancellationToken cancellationToken)
    {
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task first;
        TimeSpan wait;
        lock (_gate)
        {
            if (_firstWaits.Task.IsCompleted && _waitingSinceMs is null)
            {
                _firstWaits = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            var pausedMs = _pausedUntilMs - handouts.NowMs;
            first = _waitingSinceMs is null ? _firstWaits.Task : Task.Delay(Timeout.InfiniteTimeSpan, timeProvider, ended.Token);
            wait = pausedMs > 0 && pausedMs < FlushInterval.TotalMilliseconds ? TimeSpan.FromMilliseconds(pausedMs) : FlushInterval;
        }

        if (await Task.WhenAny(first, Task.Delay(wait, timeProvider, ended.Token)) == first)
        {
            await Task.Delay(GatherDelay, timeProvider, cancellationToken);
        }

        await ended.CancelAsync();
        cancellationToken.ThrowIfCancellationRequested();
    }

    private void RequeueTags(ReadOnlySpan<string> tags, int firstCount, long waitingSinceMs)
    {
        lock (_gate)
        {
            _waitingSinceMs = waitingSinceMs;
            for (var i = 0; i < tags.Length; i++)
            {
                if (i < firstCount)
                {
                    AddTagOrCoalesceLocked(tags[i]);
                }
                else
                {
                    AddSecondLocked(tags[i], 0);
                }
            }
        }
    }

    private void AddSecondLocked(string tag, long dueMs)
    {
        if (_secondPurges.Count >= MaxPendingTags)
        {
            tag = TryExtractDatabaseTag(tag) ?? tag;
        }

        _secondPurges[tag] = Math.Max(_secondPurges.GetValueOrDefault(tag), dueMs);
    }

    private void AddTagOrCoalesceLocked(string tag)
    {
        if (_pendingTags.Count < MaxPendingTags)
        {
            _pendingTags.Add(tag);
            return;
        }

        if (TryExtractDatabaseTag(tag) is { } dbTag && _overflowDatabaseTags.Count < MaxOverflowDatabaseTags)
        {
            _overflowDatabaseTags.Add(dbTag);
        }
    }

    private void AddCoarseDatabaseTagLocked(string projectId, string database)
    {
        var dbTag = ReadCacheHeaders.DatabaseTag(projectId, database);
        if (_pendingTags.Count < MaxPendingTags)
        {
            _pendingTags.Add(dbTag);
            return;
        }

        if (_overflowDatabaseTags.Count < MaxOverflowDatabaseTags)
        {
            _overflowDatabaseTags.Add(dbTag);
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

    public void EnqueueCreatedDocument(string projectId, string database, string collection) =>
        Enqueue(new CollectionPurgeKey(projectId, database, collection), allDocuments: false, documentId: null);

    public void EnqueueDocument(string projectId, string database, string collection, string? documentId) =>
        Enqueue(new CollectionPurgeKey(projectId, database, collection), allDocuments: documentId is not { Length: > 0 }, documentId);

    public void EnqueueCollection(string projectId, string database, string collection) =>
        Enqueue(new CollectionPurgeKey(projectId, database, collection), allDocuments: true, documentId: null);

    private void Enqueue(CollectionPurgeKey key, bool allDocuments, string? documentId)
    {
        if (!config.CloudflarePurgeEnabled || PlatformIdentity.IsProtectedDatabase(key.ProjectId, key.Database) || NeverCached(key.ProjectId, key.Database))
        {
            return;
        }

        lock (_gate)
        {
            NoteWaitingLocked();
            if (!_collections.TryGetValue(key, out var state))
            {
                if (_collections.Count >= MaxPendingCollections)
                {
                    AddCoarseDatabaseTagLocked(key.ProjectId, key.Database);
                    AddSecondLocked(ReadCacheHeaders.DatabaseTag(key.ProjectId, key.Database), handouts.NowMs + SecondPurgeMs);
                    return;
                }

                state = new CollectionPurgeState();
                _collections[key] = state;
            }

            state.AllDocuments |= allDocuments;
            if (!state.AllDocuments && documentId is not null)
            {
                state.DocumentIds ??= new HashSet<string>(StringComparer.Ordinal);
                state.DocumentIds.Add(documentId);
                state.AllDocuments = state.DocumentIds.Count > MaxDocumentIdsPerCollection;
            }

            if (handouts.HandedOutWithin(SecondPurgeMs, key.ProjectId, key.Database, key.Collection, state.AllDocuments ? null : documentId))
            {
                state.SecondDueMs = handouts.NowMs + SecondPurgeMs;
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

    public Task FlushAsync(CancellationToken cancellationToken) => FlushAsync(stopping: false, cancellationToken);

    private async Task FlushAsync(bool stopping, CancellationToken cancellationToken)
    {
        if (!config.CloudflarePurgeEnabled
            || (!stopping && timeProvider.GetUtcNow().UtcTicks < Volatile.Read(ref _cooldownUntilUtcTicks)))
        {
            return;
        }

        var (tags, firstCount, waitingSinceMs) = DrainPending(stopping);
        for (var offset = 0; offset < tags.Length; offset += MaxTagsPerRequest)
        {
            try
            {
                if (await SendChunkAsync(tags[offset..Math.Min(offset + MaxTagsPerRequest, tags.Length)], cancellationToken) == FlushAction.RequeueRemainingTags)
                {
                    RequeueTags(tags.AsSpan(offset), firstCount - offset, waitingSinceMs);
                    return;
                }

                _longestWaitMs = Math.Max(_longestWaitMs, handouts.NowMs - waitingSinceMs);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                RequeueTags(tags.AsSpan(offset), firstCount - offset, waitingSinceMs);
                throw;
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!config.CloudflarePurgeEnabled)
        {
            return;
        }

        try
        {
            while (true)
            {
                await WaitForWorkAsync(stoppingToken);
                await FlushAsync(stoppingToken);
                ReportRefusals(handouts.NowMs >= _nextRefusalReportMs);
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
            await FlushAsync(stopping: true, linked.Token);
            while (HasPending())
            {
                await Task.Delay(StopRepeatDelay, timeProvider, linked.Token);
                await FlushAsync(stopping: true, linked.Token);
            }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            LogShutdownFlushTimedOut(logger);
        }

        ReportRefusals(due: true);
    }

    private void ReportRefusals(bool due)
    {
        if (!due || _refusals == 0)
        {
            return;
        }

        int waiting;
        long oldestMs;
        lock (_gate)
        {
            waiting = _pendingTags.Count + _overflowDatabaseTags.Count + _collections.Sum(static entry => TagsOf(entry.Key, entry.Value).Count());
            oldestMs = _waitingSinceMs is { } since ? handouts.NowMs - since : 0;
        }

        LogRefusals(logger, _refusals, waiting, oldestMs / 1000, Math.Max(_longestWaitMs, oldestMs) / 1000);
        _refusals = 0;
        _longestWaitMs = 0;
        _nextRefusalReportMs = handouts.NowMs + RefusalReportMs;
    }

    private bool HasPending()
    {
        lock (_gate)
        {
            return _pendingTags.Count + _overflowDatabaseTags.Count + _collections.Count + _secondPurges.Count > 0;
        }
    }

    private (string[] Tags, int FirstCount, long WaitingSinceMs) DrainPending(bool stopping)
    {
        lock (_gate)
        {
            var nowMs = handouts.NowMs;
            if (!stopping && nowMs < _pausedUntilMs)
            {
                return ([], 0, nowMs);
            }

            var dueMs = stopping ? long.MaxValue : nowMs;
            var first = new HashSet<string>(_pendingTags, StringComparer.Ordinal);
            first.UnionWith(_overflowDatabaseTags);
            _pendingTags.Clear();
            _overflowDatabaseTags.Clear();
            foreach (var (key, state) in _collections)
            {
                foreach (var tag in TagsOf(key, state))
                {
                    first.Add(tag);
                    if (state.SecondDueMs > dueMs)
                    {
                        AddSecondLocked(tag, state.SecondDueMs);
                    }
                }
            }

            _collections.Clear();
            var second = _secondPurges.Where(purge => purge.Value <= dueMs).Select(static purge => purge.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var tag in second)
            {
                _secondPurges.Remove(tag);
            }

            JoinByDatabase(first, second);
            second.ExceptWith(first);
            if (first.Count + second.Count > 0)
            {
                _pausedUntilMs = nowMs + RequestPauseMs;
            }

            var waitingSinceMs = _waitingSinceMs ?? nowMs;
            _waitingSinceMs = null;
            return ([.. first, .. second], first.Count, waitingSinceMs);
        }
    }

    private static void JoinByDatabase(HashSet<string> first, HashSet<string> second)
    {
        var tooMany = first.Count + second.Count - MaxTagsPerRequest;
        if (tooMany <= 0)
        {
            return;
        }

        foreach (var tags in first.Concat(second).GroupBy(TryExtractDatabaseTag, StringComparer.Ordinal).Where(static tags => tags.Key is not null).OrderByDescending(static tags => tags.Count()).ToList())
        {
            var joined = tags.ToList();
            if (tooMany <= 0 || joined.Count < 2)
            {
                return;
            }

            var target = joined.Exists(first.Contains) ? first : second;
            first.ExceptWith(joined);
            second.ExceptWith(joined);
            target.Add(tags.Key!);
            tooMany -= joined.Count - 1;
        }
    }

    private static IEnumerable<string> TagsOf(CollectionPurgeKey key, CollectionPurgeState state)
    {
        yield return ReadCacheHeaders.CollectionTag(key.ProjectId, key.Database, key.Collection);
        if (state.AllDocuments)
        {
            yield return ReadCacheHeaders.AllDocumentsTag(key.ProjectId, key.Database, key.Collection);
            yield break;
        }

        foreach (var id in state.DocumentIds ?? [])
        {
            yield return ReadCacheHeaders.DocumentTag(key.ProjectId, key.Database, key.Collection, id);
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
            _rateLimitStreak = 0;
            _latestRepeat = default;
            Volatile.Write(ref _transientFailureStreak, 0);
            return FlushAction.NextChunk;
        }

        FlushAction PauseForRateLimit(TimeSpan? retryAfter)
        {
            ApplyCooldown(NextRepeatDelay(), retryAfter);
            return FlushAction.RequeueRemainingTags;
        }

        FlushAction HandleTransientFailure(int tagCount, TimeSpan? retryAfter)
        {
            var streak = Interlocked.Increment(ref _transientFailureStreak);
            if (streak <= MaxTransientRequeueAttempts)
            {
                ApplyCooldown(BackoffDelay(streak), retryAfter);
                return FlushAction.RequeueRemainingTags;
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

    private static TimeSpan BackoffDelay(int streak) =>
        TimeSpan.FromSeconds(Math.Min(MaxRateLimitBackoffSeconds, 1 << Math.Min(streak, 5)));

    private TimeSpan NextRepeatDelay()
    {
        var now = timeProvider.GetUtcNow();
        if (now >= _latestRepeat)
        {
            _rateLimitStreak++;
            _latestRepeat = now + BackoffDelay(_rateLimitStreak);
        }

        var longest = BackoffDelay(_rateLimitStreak);
        var spread = longest * (0.25 + (Random.Shared.NextDouble() * 0.75));
        var untilLatest = _latestRepeat - now;
        return spread < untilLatest ? spread : untilLatest;
    }

    private void ApplyCooldown(TimeSpan delay, TimeSpan? retryAfter)
    {
        if (retryAfter is { } hint && hint > delay)
        {
            var maxHint = TimeSpan.FromSeconds(MaxRetryAfterSeconds);
            delay = hint > maxHint ? maxHint : hint;
        }

        var untilTicks = (timeProvider.GetUtcNow() + delay).UtcTicks;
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

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                _refusals++;
                var hint = response.Headers.RetryAfter;
                return new RateLimited(hint?.Delta ?? (hint?.Date - timeProvider.GetUtcNow()));
            }

            LogPurgeStatusFailed(logger, (int)response.StatusCode, tags.Length);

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

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cloudflare refused {Refusals} cache purge request(s) with HTTP 429 since the last line like this; {TagCount} tag(s) wait, the oldest for {OldestSeconds} s, and the longest wait was {LongestSeconds} s")]
    private static partial void LogRefusals(ILogger logger, int refusals, int tagCount, long oldestSeconds, long longestSeconds);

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
