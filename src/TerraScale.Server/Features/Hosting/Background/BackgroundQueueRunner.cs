using System.Text.Json;
using System.Text.Json.Nodes;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Queues;

namespace TerraScale.Server.Features.Hosting.Background;

internal sealed partial class BackgroundQueueRunner(
    BackgroundAppRegistry registry,
    IBackgroundQueueSource queueSource,
    IBackgroundInvoker invoker,
    BackgroundScheduler scheduler,
    TimeProvider time,
    BackgroundOptions options,
    ILogger logger,
    IBackgroundTenancy? tenancy = null,
    IBackgroundReleaseResolver? releaseResolver = null)
{
    private readonly Lock _gate = new();
    private readonly HashSet<(string AppId, string QueueName)> _dirty = [];
    private readonly Dictionary<(string AppId, string QueueName), int> _inFlight = [];
    private readonly BackgroundWakeSignal _wake = new();
    private DateTimeOffset? _nextScheduledWake;
    private int _roundRobinIndex;
    private long _pollCycles;

    public long PollCycles => Interlocked.Read(ref _pollCycles);

    public void OnAppChanged(AppKey key, BackgroundAppSnapshot? previous, BackgroundAppSnapshot? current)
    {
        if (current is not null && current.Manifest.Queues.Count > 0)
        {
            lock (_gate)
            {
                for (var i = 0; i < current.Manifest.Queues.Count; i++)
                {
                    _dirty.Add((key.Id, current.Manifest.Queues[i].Name));
                }
            }

            Signal();
        }
    }

    public void OnQueueChanged(string database, string queue)
    {
        if (!registry.TryGetQueuesForDatabase(database, out var targets)) { return; }
        lock (_gate)
        {
            foreach (var target in targets)
            {
                if (target.QueueName == queue) { _dirty.Add((target.Key.Id, queue)); }
            }
        }
        Signal();
    }

    public void OnOwnerChanged()
    {
        MarkTargetsDirty(registry.AllQueues);
        Signal();
    }

    public void Signal() => _wake.Signal();

    public async Task RunAsync(CancellationToken stoppingToken)
    {
        var now = time.GetUtcNow();
        lock (_gate)
        {
            var all = registry.AllQueues;
            for (var i = 0; i < all.Length; i++)
            {
                _dirty.Add((all[i].Key.Id, all[i].QueueName));
            }
        }

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                now = time.GetUtcNow();
                var work = CollectTargets(now);
                if (work.Count > 0)
                {
                    Interlocked.Increment(ref _pollCycles);
                    await PollTargetsAsync(work, stoppingToken).ConfigureAwait(false);
                }

                var wait = ComputeNextWait(time.GetUtcNow());
                if (wait is null)
                {
                    await _wake.WaitAsync(stoppingToken).ConfigureAwait(false);
                }
                else if (wait.Value > TimeSpan.Zero)
                {
                    await _wake.WaitAsync(wait.Value, time, stoppingToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private void MarkTargetsDirty(BackgroundQueueTarget[] targets)
    {
        lock (_gate)
        {
            for (var i = 0; i < targets.Length; i++)
            {
                _dirty.Add((targets[i].Key.Id, targets[i].QueueName));
            }
        }
    }

    private void ScheduleWake(DateTimeOffset wakeAt)
    {
        lock (_gate)
        {
            if (_nextScheduledWake is null || wakeAt < _nextScheduledWake.Value)
            {
                _nextScheduledWake = wakeAt;
            }
        }
    }

    private TimeSpan? ComputeNextWait(DateTimeOffset now)
    {
        if (registry.QueueCount == 0)
        {
            return null;
        }

        lock (_gate)
        {
            if (_dirty.Count > 0)
            {
                return TimeSpan.Zero;
            }

            if (_nextScheduledWake is not { } scheduled) { return null; }
            var delay = scheduled - now;
            if (delay <= TimeSpan.Zero)
            {
                return TimeSpan.Zero;
            }

            return delay < options.MaxTimerWait ? delay : options.MaxTimerWait;
        }
    }

    private List<BackgroundQueueTarget> CollectTargets(DateTimeOffset now)
    {
        var all = registry.AllQueues;
        if (all.Length == 0)
        {
            lock (_gate)
            {
                _dirty.Clear();
                _nextScheduledWake = null;
            }

            return [];
        }

        var result = new List<BackgroundQueueTarget>();
        var scheduledDue = false;

        lock (_gate)
        {
            if (_nextScheduledWake is { } wakeAt && now >= wakeAt)
            {
                scheduledDue = true;
                _nextScheduledWake = null;
            }

            if (scheduledDue)
            {
                var start = _roundRobinIndex % all.Length;
                _roundRobinIndex = (start + 1) % all.Length;
                for (var i = 0; i < all.Length; i++)
                {
                    result.Add(all[(start + i) % all.Length]);
                }

                _dirty.Clear();
            }
            else if (_dirty.Count > 0)
            {
                var start = _roundRobinIndex % all.Length;
                _roundRobinIndex = (start + 1) % all.Length;
                for (var i = 0; i < all.Length; i++)
                {
                    var candidate = all[(start + i) % all.Length];
                    if (_dirty.Remove((candidate.Key.Id, candidate.QueueName)))
                    {
                        result.Add(candidate);
                    }
                }

                _dirty.Clear();
            }
        }

        return result;
    }

    private async ValueTask PollTargetsAsync(List<BackgroundQueueTarget> targets, CancellationToken stoppingToken)
    {

        for (var i = 0; i < targets.Count; i++)
        {
            var target = targets[i];
            var app = registry.GetApp(target.Key.Id);
            if (app is null)
            {
                continue;
            }

            if (registry.IsExportPaused(app.Key.Id, app.Version, target.Export))
            {
                continue;
            }

            var inFlight = GetInFlight(target);
            var available = target.Concurrency - inFlight;
            if (available <= 0)
            {
                continue;
            }

            if (!scheduler.HasCapacityForApp(app.Key.Id, app.Manifest.Limits.Concurrency))
            {
                ScheduleWake(time.GetUtcNow().AddMilliseconds(100));
                continue;
            }

            var received = await queueSource.ReceiveAsync(
                app,
                target,
                available,
                options.LeaseDuration,
                stoppingToken).ConfigureAwait(false);

            switch (received)
            {
                case AppQueueBatch batch when batch.Messages.Count > 0:
                    for (var m = 0; m < batch.Messages.Count; m++)
                    {
                        var message = batch.Messages[m];
                        ScheduleWake(message.ExpiresAt);
                        IncrementInFlight(target);
                        var capturedApp = app;
                        var capturedTarget = target;
                        scheduler.TryEnqueue(
                            app.Key.Id,
                            app.Manifest.Limits.Concurrency,
                            ct => ProcessMessageAsync(capturedApp, capturedTarget, message, ct),
                            onDropped: () => DecrementInFlight(capturedTarget));
                    }

                    if (batch.Messages.Count == available && target.Concurrency - GetInFlight(target) > 0)
                    {
                        lock (_gate)
                        {
                            _dirty.Add((target.Key.Id, target.QueueName));
                        }
                    }

                    break;
                case AppQueueBatch { NextDueAt: { } due }:
                    ScheduleWake(due);
                    break;
                case AppQueueBatch:
                    break;
                case HostFailure failure:
                    if (failure.Retryable) { ScheduleWake(time.GetUtcNow().AddSeconds(5)); }
                    LogQueueReceiveFailed(logger, app.Key.Id, target.QueueName, failure.Code);
                    break;
            }
        }
    }

    private async ValueTask AckAsync(BackgroundAppSnapshot app, BackgroundQueueTarget target, AppQueueMessage message)
    {
        var started = time.GetTimestamp();
        while (await queueSource.AckAsync(app, target, message, CancellationToken.None).ConfigureAwait(false) is HostFailure { Retryable: true } failure)
        {
            if (time.GetElapsedTime(started) >= options.AckPatience)
            {
                LogAckFailed(logger, target.QueueName, message.Id, failure.Message);
                return;
            }

            await Task.Delay(options.AckRetryDelay, time, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async ValueTask ProcessMessageAsync(
        BackgroundAppSnapshot app,
        BackgroundQueueTarget target,
        AppQueueMessage message,
        CancellationToken stoppingToken)
    {
        try
        {
            var startedAt = time.GetTimestamp();
            AppTenant? tenant = null;
            if (!string.IsNullOrEmpty(message.Tenant))
            {
                tenant = app.Manifest.Tenancy is { Required: true } && tenancy is not null
                    ? await tenancy.ResolveTenantAsync(app.Key, message.Tenant, stoppingToken).ConfigureAwait(false)
                    : await queueSource.ResolveTenantAsync(app.Key, message.Tenant, stoppingToken).ConfigureAwait(false);
            }

            if (app.Manifest.Tenancy is { Required: true } tenancyBinding)
            {
                if (string.IsNullOrEmpty(message.Tenant))
                {
                    invoker.RecordFailure(app.Key, AppTrigger.Queue, app.Version, AppQueueFormat.ReasonMissingTenant, 0, message.Tenant);
                    await queueSource.DeadLetterAsync(app, target, message, AppQueueFormat.ReasonMissingTenant, stoppingToken).ConfigureAwait(false);
                    return;
                }

                if (tenant is null)
                {
                    invoker.RecordFailure(app.Key, AppTrigger.Queue, app.Version, AppQueueFormat.ReasonTenantNotFound, 0, message.Tenant);
                    await queueSource.DeadLetterAsync(app, target, message, AppQueueFormat.ReasonTenantNotFound, stoppingToken).ConfigureAwait(false);
                    return;
                }

                if (tenancy is null || !await tenancy.IsAllowedAsync(app.Key, tenancyBinding, tenant, stoppingToken).ConfigureAwait(false))
                {
                    invoker.RecordFailure(app.Key, AppTrigger.Queue, app.Version, AppQueueFormat.ReasonTenantForbidden, 0, message.Tenant);
                    await queueSource.DeadLetterAsync(app, target, message, AppQueueFormat.ReasonTenantForbidden, stoppingToken).ConfigureAwait(false);
                    return;
                }
            }

            else if (!string.IsNullOrEmpty(message.Tenant) && tenant is null)
            {
                await queueSource.DeadLetterAsync(app, target, message, AppQueueFormat.ReasonTenantNotFound, stoppingToken).ConfigureAwait(false);
                return;
            }

            var targetVersion = app.Version;
            if (releaseResolver is not null)
            {
                targetVersion = await releaseResolver.ResolveAsync(app.Key, tenant, stoppingToken).ConfigureAwait(false) switch
                {
                    AppReleaseLookupEntry found => found.Release.Version,
                    HostingError => app.Version,
                };
            }

            if (registry.IsExportPaused(app.Key.Id, targetVersion, target.Export))
            {
                await queueSource.RetryAsync(app, target, message, delay: options.MissingExportPause, error: BackgroundResultChecks.MissingExportCode, stoppingToken).ConfigureAwait(false);
                return;
            }

            await using var renewer = new BackgroundLeaseRenewer(
                time,
                options.LeaseDuration,
                async ct => await queueSource.ExtendLeaseAsync(app, target, message, options.LeaseDuration, ct).ConfigureAwait(false) switch
                {
                    AppQueueExtended => true,
                    AppQueueLeaseLost => false,
                    HostFailure => true,
                },
                stoppingToken);

            var payloadNode = message.Payload.ValueKind == JsonValueKind.Undefined
                ? null
                : JsonNode.Parse(message.Payload.GetRawText());
            var metaObj = new JsonObject
            {
                ["queue"] = target.QueueName,
                ["id"] = message.Id,
                ["attempt"] = message.Attempt,
                ["payload"] = payloadNode,
                ["tenant"] = JsonSerializer.SerializeToNode(tenant, HostingJson.Options),
            };
            var meta = JsonSerializer.SerializeToElement(metaObj);

            var result = await invoker.InvokeCurrentAsync(
                app.Key,
                AppTrigger.Queue,
                user: null,
                tenant,
                new AppCall(target.Export, meta),
                renewer.WorkToken,
                message.Traceparent).ConfigureAwait(false);

            await renewer.StopAsync().ConfigureAwait(false);
            if (renewer.LeaseLost)
            {
                return;
            }

            var durationMs = (int)Math.Max(0, time.GetElapsedTime(startedAt).TotalMilliseconds);
            if (BackgroundResultChecks.TryExtractFailure(result, out var errorCode, out var missingExport))
            {
                if (missingExport)
                {
                    var pauseAll = app.Manifest.Tenancy is not { Required: true } && string.Equals(targetVersion, app.Version, StringComparison.Ordinal);
                    if (registry.TryMarkMissingExportReported(app.Key.Id, targetVersion, target.Export, pauseTrigger: true))
                    {
                        invoker.RecordMissingExport(app.Key, AppTrigger.Queue, targetVersion, target.Export, message.Tenant);
                    }

                    await queueSource.RetryAsync(app, target, message, delay: pauseAll ? null : options.MissingExportPause, error: errorCode, stoppingToken).ConfigureAwait(false);
                    return;
                }

                invoker.RecordFailure(app.Key, AppTrigger.Queue, targetVersion, errorCode, durationMs, message.Tenant);
                var isDeadLetter = target.MaxAttempts > 0 && message.Attempt >= target.MaxAttempts;
                if (result is AppCallOutput output
                    && BackgroundResultChecks.TryExtractAppOutputError(output, out var appCode, out var appMessage, out var appStack))
                {
                    if (isDeadLetter)
                    {
                        invoker.RecordError(
                            app.Key,
                            AppTrigger.Queue,
                            targetVersion,
                            target.Export,
                            AppQueueFormat.ReasonMaxAttempts,
                            $"Queue '{target.QueueName}' dead-lettered message after {message.Attempt} attempts: {appMessage}",
                            appStack,
                            tenant?.Id,
                            traceId: BackgroundResultChecks.ExtractTraceId(message.Traceparent),
                            tags: new Dictionary<string, string>(3, StringComparer.Ordinal)
                            {
                                ["queue"] = target.QueueName,
                                ["dead_letter"] = "true",
                                ["cause"] = appCode,
                            });
                    }
                    else
                    {
                        invoker.RecordError(
                            app.Key,
                            AppTrigger.Queue,
                            targetVersion,
                            target.Export,
                            appCode,
                            appMessage,
                            appStack,
                            tenant?.Id,
                            traceId: BackgroundResultChecks.ExtractTraceId(message.Traceparent),
                            tags: new Dictionary<string, string>(1, StringComparer.Ordinal) { ["queue"] = target.QueueName });
                    }
                }

                if (isDeadLetter)
                {
                    await queueSource.DeadLetterAsync(app, target, message, AppQueueFormat.ReasonMaxAttempts, stoppingToken).ConfigureAwait(false);
                    return;
                }

                var retried = await queueSource.RetryAsync(app, target, message, delay: null, error: errorCode, stoppingToken).ConfigureAwait(false);
                if (retried is AppQueueRetryScheduled scheduled)
                {
                    ScheduleWake(scheduled.VisibleAt);
                    Signal();
                }

                return;
            }

            await AckAsync(app, target, message).ConfigureAwait(false);
        }
        finally
        {
            DecrementInFlight(target);
            lock (_gate)
            {
                if (!registry.IsExportPaused(app.Key.Id, app.Version, target.Export))
                {
                    _dirty.Add((target.Key.Id, target.QueueName));
                }
            }

            Signal();
        }
    }

    private int GetInFlight(BackgroundQueueTarget target)
    {
        lock (_gate)
        {
            return _inFlight.GetValueOrDefault((target.Key.Id, target.QueueName));
        }
    }

    private void IncrementInFlight(BackgroundQueueTarget target)
    {
        lock (_gate)
        {
            var key = (target.Key.Id, target.QueueName);
            _inFlight[key] = _inFlight.GetValueOrDefault(key) + 1;
        }
    }

    private void DecrementInFlight(BackgroundQueueTarget target)
    {
        lock (_gate)
        {
            var key = (target.Key.Id, target.QueueName);
            if (_inFlight.TryGetValue(key, out var count) && count > 1)
            {
                _inFlight[key] = count - 1;
            }
            else
            {
                _inFlight.Remove(key);
            }
        }
    }

    [LoggerMessage(EventId = 7812, Level = LogLevel.Warning, Message = "Queue receive failed for app {AppId} queue {QueueName}: {Code}")]
    private static partial void LogQueueReceiveFailed(ILogger logger, string appId, string queueName, string code);

    [LoggerMessage(EventId = 7816, Level = LogLevel.Warning, Message = "Message {MessageId} of queue {QueueName} was processed but not acknowledged, so it can run again: {Reason}")]
    private static partial void LogAckFailed(ILogger logger, string queueName, string messageId, string reason);
}
