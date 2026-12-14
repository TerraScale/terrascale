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
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ShutdownFlushTimeout = TimeSpan.FromSeconds(5);

    private readonly record struct Purged;

    private readonly record struct PurgeRejected;

    private readonly record struct RetryPurge(TimeSpan? RetryAfter = null);

    private readonly union PurgeOutcome(Purged, PurgeRejected, RetryPurge);

    private readonly Lock _gate = new();
    private HashSet<string> _pending = new(StringComparer.Ordinal);

    public void Enqueue(string tag)
    {
        if (!config.CloudflarePurgeEnabled || string.IsNullOrEmpty(tag))
        {
            return;
        }

        lock (_gate)
        {
            if (_pending.Count < MaxPendingTags)
            {
                _pending.Add(tag);
            }
        }
    }

    public void Enqueue(params ReadOnlySpan<string> tags)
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

                if (_pending.Count >= MaxPendingTags)
                {
                    break;
                }

                _pending.Add(tag);
            }
        }
    }

    public void EnqueueDocument(string projectId, string database, string collection, string? documentId = null)
    {
        if (!config.CloudflarePurgeEnabled || PlatformIdentity.IsProtectedDatabase(projectId, database))
        {
            return;
        }

        var collectionTag = ReadCacheHeaders.CollectionTag(projectId, database, collection);
        if (documentId is { Length: > 0 })
        {
            Enqueue(collectionTag, ReadCacheHeaders.DocumentTag(projectId, database, collection, documentId));
            return;
        }

        EnqueueCollection(projectId, database, collection);
    }

    public void EnqueueCollection(string projectId, string database, string collection)
    {
        if (!config.CloudflarePurgeEnabled || PlatformIdentity.IsProtectedDatabase(projectId, database))
        {
            return;
        }

        Enqueue(ReadCacheHeaders.CollectionTag(projectId, database, collection),
            ReadCacheHeaders.AllDocumentsTag(projectId, database, collection));
    }

    public void EnqueueDatabase(string projectId, string database)
    {
        if (!config.CloudflarePurgeEnabled || PlatformIdentity.IsProtectedDatabase(projectId, database))
        {
            return;
        }

        Enqueue(ReadCacheHeaders.DatabaseTag(projectId, database));
    }

    public async Task FlushAsync(CancellationToken cancellationToken)
    {
        if (!config.CloudflarePurgeEnabled)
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
                await SendChunkAsync(chunk, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Enqueue(tags.AsSpan(offset));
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
        HashSet<string> drained;
        lock (_gate)
        {
            if (_pending.Count == 0)
            {
                return [];
            }

            drained = _pending;
            _pending = new HashSet<string>(StringComparer.Ordinal);
        }

        var result = new string[drained.Count];
        drained.CopyTo(result);
        return result;
    }

    private async ValueTask SendChunkAsync(string[] tags, CancellationToken cancellationToken)
    {
        var started = timeProvider.GetTimestamp();
        var remaining = RequestTimeout;
        for (var attempt = 0; remaining > TimeSpan.Zero; attempt++)
        {
            var retry = await TrySendChunkAsync(tags, remaining, cancellationToken) switch
            {
                Purged => null,
                PurgeRejected => null,
                RetryPurge transient => (RetryPurge?)transient,
            };
            if (retry is null || attempt >= 2)
            {
                return;
            }

            var backoff = attempt == 0 ? FlushInterval : TimeSpan.FromSeconds(1);
            var delay = retry.Value.RetryAfter is { } hint && hint > backoff ? hint : backoff;
            if (delay > RequestTimeout - timeProvider.GetElapsedTime(started))
            {
                return;
            }

            await Task.Delay(delay, timeProvider, cancellationToken);
            remaining = RequestTimeout - timeProvider.GetElapsedTime(started);
        }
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
            if (response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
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
}
