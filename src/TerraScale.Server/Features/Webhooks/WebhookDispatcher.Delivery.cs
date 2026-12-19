using System.Buffers;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;

namespace TerraScale.Server.Features.Webhooks;

public sealed partial class WebhookDispatcher
{
    private const int MaxDrainBytes = 4096;

    private static readonly int[] FailFastStatuses = [400, 401, 403, 404, 405, 406, 410, 411, 413, 414, 415, 422, 451];

    public static bool IsPermanentStatus(int statusCode) => FailFastStatuses.Contains(statusCode);

    public async ValueTask<WebhookRedeliverOutcome> RedeliverAsync(WebhookRecord hook, string deliveryId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(hook);
        var found = await _store.GetDeliveryAsync(deliveryId, cancellationToken);
        return found switch
        {
            WebhookDeliveryRecord original when !string.Equals(original.WebhookId, hook.Id, StringComparison.Ordinal) =>
                new WebhookNotFound($"Delivery '{deliveryId}' not found."),
            WebhookDeliveryRecord original when WebhookDeliveryStatus.IsOpen(original.Status) =>
                new WebhookInvalid($"Delivery '{deliveryId}' is still {original.Status}; wait for it to finish before redelivering."),
            WebhookDeliveryRecord original => await InsertRedeliveryAsync(hook, original, cancellationToken),
            WebhookLeaseLost lost => ClaimedElsewhere(lost),
            WebhookNotFound missing => missing,
            WebhookStorageFailure failure => failure,
        };
    }

    private async ValueTask<WebhookRedeliverOutcome> InsertRedeliveryAsync(WebhookRecord hook, WebhookDeliveryRecord original, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var inserted = await _store.InsertDeliveryAsync(
            new NewWebhookDelivery(
                WebhookPayloads.NewDeliveryId(now),
                hook.Id,
                hook.ProjectId,
                _engine.NodeId,
                original.EventId,
                original.EventType,
                original.Payload,
                _config.MaxAttempts,
                now),
            cancellationToken);
        ScheduleHookScan(hook.Id, hook.ProjectId, now);
        return inserted switch
        {
            WebhookDeliveryRecord created => created.ToInfo(),
            WebhookLeaseLost lost => ClaimedElsewhere(lost),
            WebhookNotFound missing => missing,
            WebhookStorageFailure failure => failure,
        };
    }

    private async Task RunAsync(WebhookDueDelivery delivery, CancellationToken cancellationToken)
    {
        WebhookDeliveryOutcome? outcome = null;
        try
        {
            outcome = await DispatchAsync(delivery, cancellationToken);
            var failure = outcome switch
            {
                WebhookDeliveryRecord => null,
                WebhookLeaseLost => null,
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
            LogDispatchFailed(_logger, ex, delivery.Id);
        }
        finally
        {
            EndFlightAndFollowUp(delivery, outcome);
        }
    }

    private async ValueTask<WebhookDeliveryOutcome> DispatchAsync(WebhookDueDelivery candidate, CancellationToken cancellationToken)
    {
        var current = candidate.Record is { } prefetched
            ? (WebhookDeliveryOutcome)prefetched
            : await _store.GetDeliveryAsync(candidate.Id, cancellationToken);
        var now = _time.GetUtcNow();
        return current switch
        {
            WebhookDeliveryRecord delivery when IsDueHere(delivery, now) && !HeldForSettle(delivery.NextAttemptAt, now) => await AttemptAsync(delivery, cancellationToken),
            WebhookDeliveryRecord delivery => delivery,
            WebhookLeaseLost lost => lost,
            WebhookNotFound missing => missing,
            WebhookStorageFailure failure => failure,
        };
    }

    private bool IsDueHere(WebhookDeliveryRecord delivery, DateTimeOffset now) =>
        WebhookDeliveryStatus.IsOpen(delivery.Status)
        && string.Equals(delivery.OriginNode, NodeId, StringComparison.Ordinal)
        && (delivery.NextAttemptAt is not { } next || next <= now)
        && !IsLeasedElsewhere(delivery, now);

    private bool IsLeasedElsewhere(WebhookDeliveryRecord delivery, DateTimeOffset now) =>
        delivery.LeaseOwner is { Length: > 0 } owner
        && !string.Equals(owner, NodeId, StringComparison.Ordinal)
        && delivery.LeaseUntil is { } until
        && until > now;

    private async ValueTask<WebhookDeliveryOutcome> AttemptAsync(WebhookDeliveryRecord delivery, CancellationToken cancellationToken)
    {
        if (TryGetCachedWebhook(delivery.ProjectId, delivery.WebhookId) is { } cached)
        {
            return !cached.Enabled
                ? await AbandonAsync(delivery, "Webhook is disabled.")
                : await SendAndRecordAsync(delivery, cached, cancellationToken);
        }

        var hook = await _store.GetWebhookAsync(delivery.WebhookId, cancellationToken);
        return hook switch
        {
            WebhookRecord record when !record.Enabled => await AbandonAsync(delivery, "Webhook is disabled."),
            WebhookRecord record => await SendAndRecordAsync(delivery, record, cancellationToken),
            WebhookNotFound => await AbandonAsync(delivery, "Webhook no longer exists."),
            WebhookStorageFailure failure => failure,
        };
    }

    private WebhookRecord? TryGetCachedWebhook(string projectId, string webhookId)
    {
        if (_store.TryGetCachedById(webhookId, out var byId))
        {
            return byId;
        }

        if (!_store.TryGetCached(projectId, out var hooks))
        {
            return null;
        }

        for (var i = 0; i < hooks.Length; i++)
        {
            if (string.Equals(hooks[i].Id, webhookId, StringComparison.Ordinal))
            {
                return hooks[i];
            }
        }

        return null;
    }

    private async ValueTask<WebhookTestOutcome> PingLimitedAsync(WebhookRecord hook, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        lock (_inFlightGate)
        {
            if (_lastPing.TryGetValue(hook.Id, out var last) && now - last < PingMinInterval)
            {
                return new WebhookRateLimited("Test pings are limited to one every 2 seconds per webhook.", PingMinInterval - (now - last));
            }

            if (_lastPing.Count >= MaxTrackedHooks)
            {
                _lastPing.Clear();
            }

            _lastPing[hook.Id] = now;
        }

        if (!await _pingGate.WaitAsync(PingWaitTimeout, cancellationToken))
        {
            return new WebhookRateLimited("Too many test pings are in flight; retry shortly.", TimeSpan.FromSeconds(1));
        }

        try
        {
            return await PingAsync(hook, cancellationToken);
        }
        finally
        {
            _pingGate.Release();
        }
    }

    private async ValueTask<WebhookTestOutcome> PingAsync(WebhookRecord hook, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var deliveryId = WebhookPayloads.NewDeliveryId(now);
        var eventId = WebhookPayloads.NewEventId(now);
        var payload = WebhookPayloads.Serialize(
            eventId,
            WebhookEventTypes.Ping,
            hook.ProjectId,
            now,
            new PingEventData(hook.Id, "TerraScale webhook test ping."));
        MarkPingFlight(deliveryId, true);
        WebhookDeliveryRecord? inserted = null;
        try
        {
            var created = await _store.InsertDeliveryAsync(
                new NewWebhookDelivery(deliveryId, hook.Id, hook.ProjectId, _engine.NodeId, eventId, WebhookEventTypes.Ping, payload, PingMaxAttempts, now),
                cancellationToken);
            if (created is WebhookDeliveryRecord record)
            {
                inserted = record;
            }

            var sent = created switch
            {
                WebhookDeliveryRecord delivery => await SendAndRecordAsync(delivery, hook, cancellationToken),
                WebhookLeaseLost lost => ClaimedElsewhere(lost),
                WebhookNotFound missing => missing,
                WebhookStorageFailure failure => failure,
            };
            inserted = null;
            return sent switch
            {
                WebhookDeliveryRecord delivery => delivery.ToInfo(),
                WebhookLeaseLost lost => ClaimedElsewhere(lost),
                WebhookNotFound missing => missing,
                WebhookStorageFailure failure => failure,
            };
        }
        finally
        {
            if (inserted is { } abandoned)
            {
                await AbandonAsync(abandoned, "Test ping was canceled before it completed.");
            }

            MarkPingFlight(deliveryId, false);
        }
    }

    private void MarkPingFlight(string deliveryId, bool active)
    {
        lock (_inFlightGate)
        {
            if (active)
            {
                _inFlight.Add(deliveryId);
            }
            else
            {
                _inFlight.Remove(deliveryId);
                RecordEndedLocked(deliveryId, _time.GetUtcNow());
            }
        }
    }

    private async ValueTask<WebhookDeliveryOutcome> SendAndRecordAsync(
        WebhookDeliveryRecord delivery,
        WebhookRecord hook,
        CancellationToken cancellationToken)
    {
        if (_store.TryGetRevealedSecret(hook.SecretEnc, out var cachedSecret))
        {
            return await RecordAsync(delivery, await SendAsync(hook.Url, delivery, cachedSecret, PreviousSecret(hook), cancellationToken));
        }

        var secret = _signer.Reveal(hook.SecretEnc);
        return secret switch
        {
            string value => await RecordAsync(delivery, await SendWithCachedSecretAsync(hook, delivery, value, cancellationToken)),
            WebhookSecretUnavailable unavailable => await AbandonAsync(delivery, $"Webhook secret unavailable: {unavailable.Reason}"),
        };
    }

    private ValueTask<WebhookAttemptOutcome> SendWithCachedSecretAsync(
        WebhookRecord hook,
        WebhookDeliveryRecord delivery,
        string revealed,
        CancellationToken cancellationToken)
    {
        _store.CacheRevealedSecret(hook.SecretEnc, revealed);
        return SendAsync(hook.Url, delivery, revealed, PreviousSecret(hook), cancellationToken);
    }

    private string? PreviousSecret(WebhookRecord hook)
    {
        if (hook.PreviousSecretEnc is not { Length: > 0 } encrypted
            || hook.PreviousSecretExpiresAt is not { } expires
            || expires <= _time.GetUtcNow())
        {
            return null;
        }

        if (_store.TryGetRevealedSecret(encrypted, out var cached))
        {
            return cached;
        }

        var revealed = _signer.Reveal(encrypted) switch
        {
            string value => value,
            WebhookSecretUnavailable => null,
        };
        if (revealed is not null)
        {
            _store.CacheRevealedSecret(encrypted, revealed);
        }

        return revealed;
    }

    private ValueTask<WebhookDeliveryOutcome> RecordAsync(WebhookDeliveryRecord delivery, WebhookAttemptOutcome outcome)
    {
        var attempt = delivery.AttemptCount + 1;
        var now = _time.GetUtcNow();
        var update = outcome switch
        {
            WebhookAttemptDelivered ok => new WebhookAttemptUpdate(WebhookDeliveryStatus.Delivered, attempt, ok.StatusCode, null, ok.DurationMs, null, now),
            WebhookAttemptRejected rejected when IsPermanentStatus(rejected.StatusCode) => new WebhookAttemptUpdate(
                WebhookDeliveryStatus.Failed,
                attempt,
                rejected.StatusCode,
                Truncate(string.Create(CultureInfo.InvariantCulture, $"HTTP {rejected.StatusCode} (not retried): {rejected.Body}")),
                rejected.DurationMs,
                null,
                null),
            WebhookAttemptRejected rejected => Retry(
                delivery,
                attempt,
                rejected.StatusCode,
                Truncate(string.Create(CultureInfo.InvariantCulture, $"HTTP {rejected.StatusCode}: {rejected.Body}")),
                rejected.DurationMs,
                rejected.RetryAfter,
                now),
            WebhookAttemptErrored errored when errored.Permanent =>
                new WebhookAttemptUpdate(WebhookDeliveryStatus.Failed, attempt, null, Truncate(errored.Error), errored.DurationMs, null, null),
            WebhookAttemptErrored errored => Retry(delivery, attempt, null, Truncate(errored.Error), errored.DurationMs, null, now),
        };
        var healthy = outcome switch
        {
            WebhookAttemptDelivered => true,
            WebhookAttemptRejected rejected => rejected.StatusCode is >= 400 and < 500 and not 408 and not 429,
            WebhookAttemptErrored errored => errored.Permanent,
        };
        if (!string.Equals(delivery.EventType, WebhookEventTypes.Ping, StringComparison.Ordinal))
        {
            RecordBreaker(delivery.WebhookId, healthy);
        }

        LogAttempt(_logger, delivery.Id, delivery.EventType, attempt, update.Status, update.LastStatusCode ?? 0);
        return _store.RecordAttemptAsync(delivery.Id, delivery.UpdatedAt, NodeId, update, CancellationToken.None);
    }

    private WebhookAttemptUpdate Retry(
        WebhookDeliveryRecord delivery,
        int attempt,
        int? statusCode,
        string error,
        long durationMs,
        TimeSpan? retryAfter,
        DateTimeOffset now)
    {
        var maxAttempts = delivery.MaxAttempts > 0 ? delivery.MaxAttempts : _config.MaxAttempts;
        if (attempt >= maxAttempts)
        {
            return new WebhookAttemptUpdate(WebhookDeliveryStatus.Failed, attempt, statusCode, error, durationMs, null, null);
        }

        var delay = retryAfter is { } hinted && hinted > TimeSpan.Zero
            ? TimeSpan.FromTicks(Math.Min(hinted.Ticks, RetryAfterCap.Ticks))
            : BackoffFor(attempt);
        return new WebhookAttemptUpdate(WebhookDeliveryStatus.Retrying, attempt, statusCode, error, durationMs, now + delay, null);
    }

    private ValueTask<WebhookDeliveryOutcome> AbandonAsync(WebhookDeliveryRecord delivery, string reason) =>
        _store.RecordAttemptAsync(
            delivery.Id,
            delivery.UpdatedAt,
            NodeId,
            new WebhookAttemptUpdate(WebhookDeliveryStatus.Failed, delivery.AttemptCount, null, Truncate(reason), 0, null, null),
            CancellationToken.None);

    private static WebhookStorageFailure ClaimedElsewhere(WebhookLeaseLost lost) =>
        new($"Delivery '{lost.DeliveryId}' was claimed by another dispatcher before this node could record it.");

    private async ValueTask<WebhookAttemptOutcome> SendAsync(
        string url,
        WebhookDeliveryRecord delivery,
        string secret,
        string? previousSecret,
        CancellationToken cancellationToken)
    {
        var checkedUrl = _guard.ParseUrl(url);
        return checkedUrl switch
        {
            SsrfBlocked blocked => new WebhookAttemptErrored($"{WebhookSsrfGuard.BlockedPrefix}: {blocked.Reason}", 0) { Permanent = true },
            SsrfAllowed allowed => await PostAsync(allowed.Uri, delivery, secret, previousSecret, cancellationToken),
        };
    }

    private async ValueTask<WebhookAttemptOutcome> PostAsync(
        Uri url,
        WebhookDeliveryRecord delivery,
        string secret,
        string? previousSecret,
        CancellationToken cancellationToken)
    {
        var body = Encoding.UTF8.GetBytes(delivery.Payload);
        var timestamp = _time.GetUtcNow().ToUnixTimeSeconds();
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Content = new ByteArrayContent(body);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.TryAddWithoutValidation(WebhookSigner.SignatureHeader, WebhookSigner.Sign(secret, previousSecret, timestamp, body));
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
                var elapsed = ElapsedMs(started);
                await DrainSmallBodyAsync(response, linked.Token);
                return new WebhookAttemptDelivered(status, elapsed);
            }

            if (status is >= 300 and < 400)
            {
                var location = response.Headers.Location?.ToString() ?? "none";
                return new WebhookAttemptRejected(status, $"redirect not followed (Location: {location})", ElapsedMs(started))
                {
                    RetryAfter = ReadRetryAfter(response),
                };
            }

            string prefix;
            try
            {
                prefix = await ReadPrefixAsync(response, linked.Token);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                prefix = string.Empty;
            }

            return new WebhookAttemptRejected(status, prefix, ElapsedMs(started))
            {
                RetryAfter = ReadRetryAfter(response),
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new WebhookAttemptErrored(
                string.Create(CultureInfo.InvariantCulture, $"Timed out after {_config.Timeout.TotalSeconds:0.#}s."),
                ElapsedMs(started));
        }
        catch (HttpRequestException ex)
        {
            var described = Describe(ex);
            return new WebhookAttemptErrored(described, ElapsedMs(started)) { Permanent = IsSsrfBlock(described) };
        }
        catch (IOException ex)
        {
            var described = Describe(ex);
            return new WebhookAttemptErrored(described, ElapsedMs(started)) { Permanent = IsSsrfBlock(described) };
        }
    }

    private TimeSpan? ReadRetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        if (header?.Delta is { } delta)
        {
            return delta;
        }

        return header?.Date is { } date ? date - _time.GetUtcNow() : null;
    }

    private static bool IsSsrfBlock(string described) =>
        described.Contains(WebhookSsrfGuard.BlockedPrefix, StringComparison.Ordinal);

    private static async ValueTask DrainSmallBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var contentLength = response.Content.Headers.ContentLength;
        if (contentLength is 0 or > MaxDrainBytes)
        {
            return;
        }

        var buffer = ArrayPool<byte>.Shared.Rent(MaxDrainBytes);
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var total = 0;
            while (total < MaxDrainBytes)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, MaxDrainBytes - total), cancellationToken);
                if (read == 0)
                {
                    return;
                }

                total += read;
            }

            _ = await stream.ReadAsync(buffer.AsMemory(0, 1), cancellationToken);
        }
        catch (IOException)
        {
        }
        catch (HttpRequestException)
        {
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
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

    private long ElapsedMs(long started) => (long)_time.GetElapsedTime(started).TotalMilliseconds;
}
