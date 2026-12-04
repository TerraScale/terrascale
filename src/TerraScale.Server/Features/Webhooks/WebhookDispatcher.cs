using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Channels;
using TerraScale.Engine;

namespace TerraScale.Server.Features.Webhooks;

public sealed partial class WebhookDispatcher : BackgroundService
{
    public const int MaxErrorLength = 1024;

    public const int MaxBatch = 256;

    public static readonly TimeSpan MaxBackoff = TimeSpan.FromDays(1);

    private readonly WebhookStore _store;
    private readonly WebhookSigner _signer;
    private readonly WebhookConfig _config;
    private readonly DocumentEngine _engine;
    private readonly TimeProvider _time;
    private readonly ILogger<WebhookDispatcher> _logger;
    private readonly HttpClient _client;
    private readonly SemaphoreSlim _concurrency;
    private readonly Channel<bool> _wakeup = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
    });
    private readonly Lock _inFlightGate = new();
    private readonly HashSet<string> _inFlight = new(StringComparer.Ordinal);

    public WebhookDispatcher(
        WebhookStore store,
        WebhookSigner signer,
        WebhookSsrfGuard guard,
        WebhookConfig config,
        DocumentEngine engine,
        TimeProvider time,
        ILogger<WebhookDispatcher> logger)
    {
        ArgumentNullException.ThrowIfNull(guard);
        ArgumentNullException.ThrowIfNull(config);
        _store = store;
        _signer = signer;
        _config = config;
        _engine = engine;
        _time = time;
        _logger = logger;
        _client = new HttpClient(guard.CreateHandler(), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        _concurrency = new SemaphoreSlim(config.MaxConcurrency, config.MaxConcurrency);
    }

    public string NodeId => _engine.NodeId;

    public int InFlightCount
    {
        get
        {
            lock (_inFlightGate)
            {
                return _inFlight.Count;
            }
        }
    }

    public void Nudge() => _wakeup.Writer.TryWrite(true);

    public TimeSpan BackoffFor(int attempt)
    {
        var exponent = Math.Max(0, attempt - 1);
        var seconds = _config.BaseRetryDelay.TotalSeconds * Math.Pow(5, exponent);
        return seconds >= MaxBackoff.TotalSeconds ? MaxBackoff : TimeSpan.FromSeconds(seconds);
    }

    public async ValueTask<WebhookTestOutcome> SendTestPingAsync(string projectId, string webhookId, CancellationToken cancellationToken)
    {
        var hook = await _store.GetWebhookAsync(webhookId, cancellationToken);
        return hook switch
        {
            WebhookRecord record when string.Equals(record.ProjectId, projectId, StringComparison.Ordinal) => await PingAsync(record, cancellationToken),
            WebhookRecord => new WebhookNotFound($"Webhook '{webhookId}' not found."),
            WebhookNotFound missing => missing,
            WebhookStorageFailure failure => failure,
        };
    }

    public override void Dispose()
    {
        _client.Dispose();
        _concurrency.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        LogStarted(_logger, _engine.NodeId, _config.MaxConcurrency, _config.AllowLoopback);
        Task<bool>? wake = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PumpAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogPumpFailed(_logger, ex);
            }

            wake ??= _wakeup.Reader.WaitToReadAsync(stoppingToken).AsTask();
            using var delayCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var delay = Task.Delay(_config.PollInterval, _time, delayCancellation.Token);
            var completed = await Task.WhenAny(wake, delay);
            if (ReferenceEquals(completed, wake))
            {
                wake = null;
                while (_wakeup.Reader.TryRead(out _))
                {
                }
            }

            await delayCancellation.CancelAsync();
        }
    }

    private async Task PumpAsync(CancellationToken cancellationToken)
    {
        var due = await _store.ListDueDeliveriesAsync(_engine.NodeId, _time.GetUtcNow(), MaxBatch, cancellationToken);
        var deliveries = due switch
        {
            IReadOnlyList<WebhookDeliveryRecord> list => list,
            WebhookStorageFailure failure => LogStorageFailure(failure),
        };
        foreach (var delivery in deliveries)
        {
            if (!TryBeginFlight(delivery.Id))
            {
                continue;
            }

            try
            {
                await _concurrency.WaitAsync(cancellationToken);
            }
            catch
            {
                EndFlight(delivery.Id);
                throw;
            }

            _ = Task.Run(() => RunAsync(delivery.Id, cancellationToken), CancellationToken.None);
        }
    }

    private WebhookDeliveryRecord[] LogStorageFailure(WebhookStorageFailure failure)
    {
        LogStorageFailed(_logger, failure.Message);
        return [];
    }

    private async Task RunAsync(string deliveryId, CancellationToken cancellationToken)
    {
        try
        {
            var outcome = await DispatchAsync(deliveryId, cancellationToken);
            var failure = outcome switch
            {
                WebhookDeliveryRecord => null,
                WebhookNotFound => null,
                WebhookStorageFailure storage => storage.Message,
            };
            if (failure is not null)
            {
                LogStorageFailed(_logger, failure);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogDispatchFailed(_logger, ex, deliveryId);
        }
        finally
        {
            _concurrency.Release();
            EndFlight(deliveryId);
        }
    }

    private async ValueTask<WebhookDeliveryOutcome> DispatchAsync(string deliveryId, CancellationToken cancellationToken)
    {
        var current = await _store.GetDeliveryAsync(deliveryId, cancellationToken);
        return current switch
        {
            WebhookDeliveryRecord delivery when IsDue(delivery) => await AttemptAsync(delivery, cancellationToken),
            WebhookDeliveryRecord delivery => delivery,
            WebhookNotFound missing => missing,
            WebhookStorageFailure failure => failure,
        };
    }

    private async ValueTask<WebhookDeliveryOutcome> AttemptAsync(WebhookDeliveryRecord delivery, CancellationToken cancellationToken)
    {
        var hook = await _store.GetWebhookAsync(delivery.WebhookId, cancellationToken);
        return hook switch
        {
            WebhookRecord record when !record.Enabled => await AbandonAsync(delivery, "Webhook is disabled."),
            WebhookRecord record => await SendAndRecordAsync(delivery, record, cancellationToken),
            WebhookNotFound => await AbandonAsync(delivery, "Webhook no longer exists."),
            WebhookStorageFailure failure => failure,
        };
    }

    private async ValueTask<WebhookTestOutcome> PingAsync(WebhookRecord hook, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var deliveryId = WebhookPayloads.NewDeliveryId();
        var eventId = WebhookPayloads.NewEventId();
        var payload = WebhookPayloads.Serialize(
            eventId,
            WebhookEventTypes.Ping,
            hook.ProjectId,
            now,
            new PingEventData(hook.Id, "TerraScale webhook test ping."));
        TryBeginFlight(deliveryId);
        try
        {
            var inserted = await _store.InsertDeliveryAsync(
                new NewWebhookDelivery(deliveryId, hook.Id, hook.ProjectId, _engine.NodeId, eventId, WebhookEventTypes.Ping, payload, _config.MaxAttempts, now),
                cancellationToken);
            var sent = inserted switch
            {
                WebhookDeliveryRecord delivery => await SendAndRecordAsync(delivery, hook, cancellationToken),
                WebhookNotFound missing => missing,
                WebhookStorageFailure failure => failure,
            };
            return sent switch
            {
                WebhookDeliveryRecord delivery => delivery.ToInfo(),
                WebhookNotFound missing => missing,
                WebhookStorageFailure failure => failure,
            };
        }
        finally
        {
            EndFlight(deliveryId);
            Nudge();
        }
    }

    private async ValueTask<WebhookDeliveryOutcome> SendAndRecordAsync(
        WebhookDeliveryRecord delivery,
        WebhookRecord hook,
        CancellationToken cancellationToken)
    {
        var secret = _signer.Reveal(hook.SecretEnc);
        return secret switch
        {
            string value => await RecordAsync(delivery, await SendAsync(hook.Url, delivery, value, cancellationToken)),
            WebhookSecretUnavailable unavailable => await AbandonAsync(delivery, $"Webhook secret unavailable: {unavailable.Reason}"),
        };
    }

    private ValueTask<WebhookDeliveryOutcome> RecordAsync(WebhookDeliveryRecord delivery, WebhookAttemptOutcome outcome)
    {
        var attempt = delivery.AttemptCount + 1;
        var now = _time.GetUtcNow();
        var update = outcome switch
        {
            WebhookAttemptDelivered ok => new WebhookAttemptUpdate(WebhookDeliveryStatus.Delivered, attempt, ok.StatusCode, null, ok.DurationMs, null, now),
            WebhookAttemptRejected rejected => Retry(
                delivery,
                attempt,
                rejected.StatusCode,
                Truncate(string.Create(CultureInfo.InvariantCulture, $"HTTP {rejected.StatusCode}: {rejected.Body}")),
                rejected.DurationMs,
                now),
            WebhookAttemptErrored errored => Retry(delivery, attempt, null, Truncate(errored.Error), errored.DurationMs, now),
        };
        LogAttempt(_logger, delivery.Id, delivery.EventType, attempt, update.Status, update.LastStatusCode ?? 0);
        return _store.RecordAttemptAsync(delivery.Id, update, CancellationToken.None);
    }

    private WebhookAttemptUpdate Retry(
        WebhookDeliveryRecord delivery,
        int attempt,
        int? statusCode,
        string error,
        long durationMs,
        DateTimeOffset now)
    {
        var maxAttempts = delivery.MaxAttempts > 0 ? delivery.MaxAttempts : _config.MaxAttempts;
        return attempt >= maxAttempts
            ? new WebhookAttemptUpdate(WebhookDeliveryStatus.Failed, attempt, statusCode, error, durationMs, null, null)
            : new WebhookAttemptUpdate(WebhookDeliveryStatus.Retrying, attempt, statusCode, error, durationMs, now + BackoffFor(attempt), null);
    }

    private ValueTask<WebhookDeliveryOutcome> AbandonAsync(WebhookDeliveryRecord delivery, string reason) =>
        _store.RecordAttemptAsync(
            delivery.Id,
            new WebhookAttemptUpdate(WebhookDeliveryStatus.Failed, delivery.AttemptCount, null, Truncate(reason), 0, null, null),
            CancellationToken.None);

    private async ValueTask<WebhookAttemptOutcome> SendAsync(
        string url,
        WebhookDeliveryRecord delivery,
        string secret,
        CancellationToken cancellationToken)
    {
        var body = Encoding.UTF8.GetBytes(delivery.Payload);
        var timestamp = _time.GetUtcNow().ToUnixTimeSeconds();
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Content = new ByteArrayContent(body);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.TryAddWithoutValidation(WebhookSigner.SignatureHeader, WebhookSigner.Sign(secret, timestamp, body));
        request.Headers.TryAddWithoutValidation(WebhookSigner.EventHeader, delivery.EventType);
        request.Headers.TryAddWithoutValidation(WebhookSigner.DeliveryHeader, delivery.Id);
        request.Headers.TryAddWithoutValidation("User-Agent", WebhookSigner.UserAgent);
        using var timeout = new CancellationTokenSource(_config.Timeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var started = _time.GetTimestamp();
        try
        {
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            var status = (int)response.StatusCode;
            if (status is >= 200 and < 300)
            {
                return new WebhookAttemptDelivered(status, ElapsedMs(started));
            }

            if (status is >= 300 and < 400)
            {
                var location = response.Headers.Location?.ToString() ?? "none";
                return new WebhookAttemptRejected(status, $"redirect not followed (Location: {location})", ElapsedMs(started));
            }

            return new WebhookAttemptRejected(status, await ReadPrefixAsync(response, linked.Token), ElapsedMs(started));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new WebhookAttemptErrored(
                string.Create(CultureInfo.InvariantCulture, $"Timed out after {_config.Timeout.TotalSeconds:0.#}s."),
                ElapsedMs(started));
        }
        catch (HttpRequestException ex)
        {
            return new WebhookAttemptErrored(Describe(ex), ElapsedMs(started));
        }
        catch (IOException ex)
        {
            return new WebhookAttemptErrored(Describe(ex), ElapsedMs(started));
        }
    }

    private static async ValueTask<string> ReadPrefixAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var buffer = new byte[MaxErrorLength];
            var total = 0;
            while (total < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken);
                if (read == 0)
                {
                    break;
                }

                total += read;
            }

            return Encoding.UTF8.GetString(buffer, 0, total);
        }
        catch (IOException)
        {
            return string.Empty;
        }
        catch (HttpRequestException)
        {
            return string.Empty;
        }
    }

    private static string Describe(Exception ex)
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (current.Message.Contains(WebhookSsrfGuard.BlockedPrefix, StringComparison.Ordinal))
            {
                return current.Message;
            }
        }

        return ex.InnerException is { } inner ? $"{ex.Message} {inner.Message}" : ex.Message;
    }

    private static string Truncate(string value) =>
        value.Length <= MaxErrorLength ? value : value[..MaxErrorLength];

    private bool IsDue(WebhookDeliveryRecord delivery) =>
        WebhookDeliveryStatus.IsOpen(delivery.Status)
        && string.Equals(delivery.OriginNode, _engine.NodeId, StringComparison.Ordinal)
        && (delivery.NextAttemptAt is not { } next || next <= _time.GetUtcNow());

    private long ElapsedMs(long started) => (long)_time.GetElapsedTime(started).TotalMilliseconds;

    private bool TryBeginFlight(string deliveryId)
    {
        lock (_inFlightGate)
        {
            return _inFlight.Add(deliveryId);
        }
    }

    private void EndFlight(string deliveryId)
    {
        lock (_inFlightGate)
        {
            _inFlight.Remove(deliveryId);
        }
    }

    [LoggerMessage(EventId = 7600, Level = LogLevel.Information, Message = "Webhook dispatcher started on node {NodeId} with concurrency {Concurrency} (loopback allowed: {AllowLoopback})")]
    private static partial void LogStarted(ILogger logger, string nodeId, int concurrency, bool allowLoopback);

    [LoggerMessage(EventId = 7601, Level = LogLevel.Error, Message = "Webhook dispatcher poll failed")]
    private static partial void LogPumpFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 7602, Level = LogLevel.Warning, Message = "Webhook delivery storage failure: {Detail}")]
    private static partial void LogStorageFailed(ILogger logger, string detail);

    [LoggerMessage(EventId = 7603, Level = LogLevel.Error, Message = "Webhook delivery {DeliveryId} dispatch failed")]
    private static partial void LogDispatchFailed(ILogger logger, Exception exception, string deliveryId);

    [LoggerMessage(EventId = 7604, Level = LogLevel.Information, Message = "Webhook delivery {DeliveryId} ({EventType}) attempt {Attempt} -> {Status} (HTTP {StatusCode})")]
    private static partial void LogAttempt(ILogger logger, string deliveryId, string eventType, int attempt, string status, int statusCode);
}
