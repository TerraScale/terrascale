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
    public const int MaxTagsPerRequest = 30;
    public static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(250);

    private const int MaxPendingTags = 100_000;
    private const int MaxPendingCollections = 10_000;
    private const int MaxOverflowDatabaseTags = 10_000;
    private const int MaxDocumentIdsPerCollection = 8;
    private const int MaxRateLimitBackoffSeconds = 30;
    private const int MaxRetryAfterSeconds = 300;
    private const int MaxTransientRequeueAttempts = 6;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ShutdownFlushTimeout = TimeSpan.FromSeconds(5);

    private readonly record struct CollectionPurgeKey(string ProjectId, string Database, string Collection);

    private sealed class CollectionPurgeState
    {
        public bool AllDocuments;
        public HashSet<string>? DocumentIds;
    }

    private readonly record struct Purged;

    private readonly record struct PurgeRejected;

    private readonly record struct RetryPurge(TimeSpan? RetryAfter = null);

    private readonly record struct RateLimited(TimeSpan? RetryAfter = null);

    private readonly union PurgeOutcome(Purged, PurgeRejected, RetryPurge, RateLimited);

    private enum FlushAction { NextChunk, RequeueRemainingTags }

    private readonly Lock _gate = new();
    private HashSet<string> _pendingTags = new(StringComparer.Ordinal);
    private HashSet<string> _overflowDatabaseTags = new(StringComparer.Ordinal);
    private Dictionary<CollectionPurgeKey, CollectionPurgeState> _collections = [];
    private long _cooldownUntilUtcTicks;
    private int _rateLimitStreak;
    private int _transientFailureStreak;

    public void EnqueueTag(string tag)
    {
        if (!config.CloudflarePurgeEnabled || string.IsNullOrEmpty(tag))
        {
            return;
        }

        lock (_gate)
        {
            AddTagOrCoalesceLocked(tag);
        }
    }

    private void RequeueTags(ReadOnlySpan<string> tags)
    {
        if (!config.CloudflarePurgeEnabled || tags.IsEmpty)
        {
            return;
        }

        lock (_gate)
        {
            foreach (var tag in tags)
            {
                if (string.IsNullOrEmpty(tag))
                {
                    continue;
                }

                AddTagOrCoalesceLocked(tag);
            }
        }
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

    public void EnqueueCreatedDocument(string projectId, string database, string collection)
    {
        if (!config.CloudflarePurgeEnabled || PlatformIdentity.IsProtectedDatabase(projectId, database))
        {
            return;
        }

        var key = new CollectionPurgeKey(projectId, database, collection);
        lock (_gate)
        {
            if (_collections.ContainsKey(key))
            {
                return;
            }

            if (_collections.Count >= MaxPendingCollections)
            {
                AddCoarseDatabaseTagLocked(projectId, database);
                return;
            }

            _collections[key] = new CollectionPurgeState();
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

        var key = new CollectionPurgeKey(projectId, database, collection);
        lock (_gate)
        {
            if (_collections.TryGetValue(key, out var state))
            {
                if (state.AllDocuments)
                {
                    return;
                }
            }
            else
            {
                if (_collections.Count >= MaxPendingCollections)
                {
                    AddCoarseDatabaseTagLocked(projectId, database);
                    return;
                }

                state = new CollectionPurgeState();
                _collections[key] = state;
            }

            var ids = state.DocumentIds;
            if (ids is null)
            {
                ids = new HashSet<string>(StringComparer.Ordinal);
                state.DocumentIds = ids;
            }
            else if (ids.Contains(documentId))
            {
                return;
            }
            else if (ids.Count >= MaxDocumentIdsPerCollection)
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

        var key = new CollectionPurgeKey(projectId, database, collection);
        lock (_gate)
        {
            if (_collections.TryGetValue(key, out var state))
            {
                if (state.AllDocuments)
                {
                    return;
                }

                state.AllDocuments = true;
                state.DocumentIds = null;
                return;
            }

            if (_collections.Count >= MaxPendingCollections)
            {
                AddCoarseDatabaseTagLocked(projectId, database);
                return;
            }

            _collections[key] = new CollectionPurgeState { AllDocuments = true };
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

        if (timeProvider.GetUtcNow().UtcTicks < Volatile.Read(ref _cooldownUntilUtcTicks))
        {
            return;
        }

        var tags = DrainPending();
        if (tags.Length == 0)
        {
            return;
        }

        for (var offset = 0; offset < tags.Length; offset += MaxTagsPerRequest)
        {
            var count = Math.Min(MaxTagsPerRequest, tags.Length - offset);
            var chunk = new string[count];
            Array.Copy(tags, offset, chunk, 0, count);
            try
            {
                if (await SendChunkAsync(chunk, cancellationToken) == FlushAction.RequeueRemainingTags)
                {
                    RequeueTags(tags.AsSpan(offset));
                    return;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                RequeueTags(tags.AsSpan(offset));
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

    private string[] DrainPending()
    {
        HashSet<string>? drainedTags = null;
        HashSet<string>? drainedOverflow = null;
        Dictionary<CollectionPurgeKey, CollectionPurgeState>? drainedCollections = null;
        lock (_gate)
        {
            if (_pendingTags.Count == 0 && _overflowDatabaseTags.Count == 0 && _collections.Count == 0)
            {
                return [];
            }

            if (_pendingTags.Count > 0)
            {
                drainedTags = _pendingTags;
                _pendingTags = new HashSet<string>(StringComparer.Ordinal);
            }

            if (_overflowDatabaseTags.Count > 0)
            {
                drainedOverflow = _overflowDatabaseTags;
                _overflowDatabaseTags = new HashSet<string>(StringComparer.Ordinal);
            }

            if (_collections.Count > 0)
            {
                drainedCollections = _collections;
                _collections = [];
            }
        }

        if (drainedOverflow is not null)
        {
            drainedTags ??= new HashSet<string>(StringComparer.Ordinal);
            foreach (var dbTag in drainedOverflow)
            {
                drainedTags.Add(dbTag);
            }
        }

        if (drainedCollections is not null)
        {
            drainedTags ??= new HashSet<string>(StringComparer.Ordinal);
            foreach (var (key, state) in drainedCollections)
            {
                drainedTags.Add(ReadCacheHeaders.CollectionTag(key.ProjectId, key.Database, key.Collection));
                if (state.AllDocuments)
                {
                    drainedTags.Add(ReadCacheHeaders.AllDocumentsTag(key.ProjectId, key.Database, key.Collection));
                }
                else if (state.DocumentIds is { Count: > 0 } ids)
                {
                    foreach (var id in ids)
                    {
                        drainedTags.Add(ReadCacheHeaders.DocumentTag(key.ProjectId, key.Database, key.Collection, id));
                    }
                }
            }
        }

        if (drainedTags is not { Count: > 0 })
        {
            return [];
        }

        var result = new string[drainedTags.Count];
        drainedTags.CopyTo(result);
        return result;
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
            return FlushAction.RequeueRemainingTags;
        }

        FlushAction HandleTransientFailure(int tagCount, TimeSpan? retryAfter)
        {
            var streak = Interlocked.Increment(ref _transientFailureStreak);
            if (streak <= MaxTransientRequeueAttempts)
            {
                ApplyCooldown(streak, retryAfter);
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

    private void ApplyCooldown(int streak, TimeSpan? retryAfter)
    {
        var shift = Math.Min(streak, 5);
        var backoffSeconds = Math.Min(MaxRateLimitBackoffSeconds, 1 << shift);
        var delay = TimeSpan.FromSeconds(backoffSeconds);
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
