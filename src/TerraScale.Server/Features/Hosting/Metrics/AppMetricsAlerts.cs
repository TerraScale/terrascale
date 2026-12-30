using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Metrics;

internal interface IAppAlertStateStore
{
    ValueTask<AppAlertState> LoadAsync(AppKey key, string kind, CancellationToken cancellationToken);

    ValueTask<AppMetricsStorageFailure?> SaveAsync(AppAlertState state, CancellationToken cancellationToken);
}

internal interface IAppAlertSink
{
    ValueTask NotifyAsync(AppAlertEvent alert, CancellationToken cancellationToken);
}

internal sealed class AppAlertEvaluator(
    IAppAlertStateStore stateStore,
    IAppAlertSink sink,
    TimeProvider timeProvider)
{
    public async ValueTask<IReadOnlyList<AppAlertEvent>> EvaluateAsync(
        AppKey key,
        AppMetricsTotals windowTotals,
        AppAlertRule rule,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(windowTotals);
        ArgumentNullException.ThrowIfNull(rule);

        if (!rule.Enabled)
        {
            return [];
        }

        var now = timeProvider.GetUtcNow();
        var nowEpoch = now.ToUnixTimeSeconds();
        var emitted = new List<AppAlertEvent>(3);

        var errorRateBreached = windowTotals.Requests >= rule.MinRequests
            && windowTotals.ErrorRate > rule.ErrorRateLimit;
        if (await StepSustainedAsync(
                key,
                AppAlertKinds.ErrorRate,
                errorRateBreached,
                windowTotals.ErrorRate,
                rule.ErrorRateLimit,
                rule.SustainedMinutes,
                rule.RecoveryMinutes,
                now,
                nowEpoch,
                $"error rate {(windowTotals.ErrorRate * 100.0):0.0}% vs limit {(rule.ErrorRateLimit * 100.0):0.0}%",
                rule.EmailEnabled,
                rule.WebhookEnabled,
                cancellationToken).ConfigureAwait(false) is { } errEvent)
        {
            emitted.Add(errEvent);
        }

        var p95Breached = windowTotals.DurationMs.Samples >= rule.MinRequests
            && windowTotals.DurationMs.P95 > rule.P95DurationMsLimit;
        if (await StepSustainedAsync(
                key,
                AppAlertKinds.P95Duration,
                p95Breached,
                windowTotals.DurationMs.P95,
                rule.P95DurationMsLimit,
                rule.SustainedMinutes,
                rule.RecoveryMinutes,
                now,
                nowEpoch,
                $"p95 duration {windowTotals.DurationMs.P95:0.#} ms vs limit {rule.P95DurationMsLimit:0.#} ms",
                rule.EmailEnabled,
                rule.WebhookEnabled,
                cancellationToken).ConfigureAwait(false) is { } p95Event)
        {
            emitted.Add(p95Event);
        }

        if (rule.DeadLetterEnabled)
        {
            if (await StepImmediateAsync(
                    key,
                    AppAlertKinds.DeadLetter,
                    windowTotals.DeadLetters > 0,
                    windowTotals.DeadLetters,
                    0,
                    rule.SustainedMinutes,
                    now,
                    nowEpoch,
                    $"{windowTotals.DeadLetters} dead-lettered message(s)",
                    rule.EmailEnabled,
                    rule.WebhookEnabled,
                    cancellationToken).ConfigureAwait(false) is { } dlEvent)
            {
                emitted.Add(dlEvent);
            }
        }

        for (var i = 0; i < emitted.Count; i++)
        {
            await sink.NotifyAsync(emitted[i], cancellationToken).ConfigureAwait(false);
        }

        return emitted;
    }

    private async ValueTask<AppAlertEvent?> StepSustainedAsync(
        AppKey key,
        string kind,
        bool breached,
        double value,
        double limit,
        int sustainedMinutes,
        int recoveryMinutes,
        DateTimeOffset now,
        long nowEpoch,
        string detail,
        bool emailEnabled,
        bool webhookEnabled,
        CancellationToken cancellationToken)
    {
        var state = await stateStore.LoadAsync(key, kind, cancellationToken).ConfigureAwait(false);
        var sustainSeconds = Math.Max(0, sustainedMinutes) * 60L;
        var recoverSeconds = Math.Max(0, recoveryMinutes) * 60L;

        AppAlertState next;
        AppAlertEvent? emitted = null;

        if (state.Status == AppAlertStatuses.Normal)
        {
            next = breached
                ? state with
                {
                    Status = sustainSeconds == 0 ? AppAlertStatuses.Firing : AppAlertStatuses.Pending,
                    Episode = sustainSeconds == 0 ? state.Episode + 1 : state.Episode,
                    BreachedSinceEpoch = nowEpoch,
                    HealthySinceEpoch = null,
                    LastValue = value,
                    LastLimit = limit,
                    UpdatedAtEpoch = nowEpoch,
                    LastStartedAtEpoch = sustainSeconds == 0 ? nowEpoch : state.LastStartedAtEpoch,
                    TriggeredValue = sustainSeconds == 0 ? value : state.TriggeredValue,
                }
                : state with
                {
                    BreachedSinceEpoch = null,
                    HealthySinceEpoch = null,
                    LastValue = value,
                    LastLimit = limit,
                    UpdatedAtEpoch = nowEpoch,
                };
            if (next.Status == AppAlertStatuses.Firing)
            {
                emitted = new AppAlertEvent(
                    key.ProjectId,
                    key.Name,
                    kind,
                    AppAlertTransition.Started,
                    next.Episode,
                    value,
                    limit,
                    sustainedMinutes,
                    now,
                    $"App '{key.Name}' alert started: {detail}.",
                    emailEnabled,
                    webhookEnabled);
            }
        }
        else if (state.Status == AppAlertStatuses.Pending)
        {
            if (!breached)
            {
                next = state with
                {
                    Status = AppAlertStatuses.Normal,
                    BreachedSinceEpoch = null,
                    HealthySinceEpoch = null,
                    LastValue = value,
                    LastLimit = limit,
                    UpdatedAtEpoch = nowEpoch,
                };
            }
            else
            {
                var since = state.BreachedSinceEpoch ?? nowEpoch;
                if (nowEpoch - since >= sustainSeconds)
                {
                    var episode = state.Episode + 1;
                    next = state with
                    {
                        Status = AppAlertStatuses.Firing,
                        Episode = episode,
                        BreachedSinceEpoch = since,
                        HealthySinceEpoch = null,
                        LastValue = value,
                        LastLimit = limit,
                        UpdatedAtEpoch = nowEpoch,
                        LastStartedAtEpoch = nowEpoch,
                        TriggeredValue = value,
                    };
                    emitted = new AppAlertEvent(
                        key.ProjectId,
                        key.Name,
                        kind,
                        AppAlertTransition.Started,
                        episode,
                        value,
                        limit,
                        sustainedMinutes,
                        now,
                        $"App '{key.Name}' alert started: {detail}.",
                        emailEnabled,
                        webhookEnabled);
                }
                else
                {
                    next = state with
                    {
                        BreachedSinceEpoch = since,
                        HealthySinceEpoch = null,
                        LastValue = value,
                        LastLimit = limit,
                        UpdatedAtEpoch = nowEpoch,
                    };
                }
            }
        }
        else
        {
            if (breached)
            {
                next = state with
                {
                    HealthySinceEpoch = null,
                    LastValue = value,
                    LastLimit = limit,
                    UpdatedAtEpoch = nowEpoch,
                };
            }
            else
            {
                var healthySince = state.HealthySinceEpoch ?? nowEpoch;
                if (nowEpoch - healthySince >= recoverSeconds)
                {
                    next = state with
                    {
                        Status = AppAlertStatuses.Normal,
                        BreachedSinceEpoch = null,
                        HealthySinceEpoch = null,
                        LastValue = value,
                        LastLimit = limit,
                        UpdatedAtEpoch = nowEpoch,
                        LastRecoveredAtEpoch = nowEpoch,
                    };
                    emitted = new AppAlertEvent(
                        key.ProjectId,
                        key.Name,
                        kind,
                        AppAlertTransition.Recovered,
                        state.Episode,
                        value,
                        limit,
                        sustainedMinutes,
                        now,
                        $"App '{key.Name}' alert recovered: {detail}.",
                        emailEnabled,
                        webhookEnabled);
                }
                else
                {
                    next = state with
                    {
                        HealthySinceEpoch = healthySince,
                        LastValue = value,
                        LastLimit = limit,
                        UpdatedAtEpoch = nowEpoch,
                    };
                }
            }
        }

        if (next != state)
        {
            await stateStore.SaveAsync(next, cancellationToken).ConfigureAwait(false);
        }

        return emitted;
    }

    private async ValueTask<AppAlertEvent?> StepImmediateAsync(
        AppKey key,
        string kind,
        bool active,
        double value,
        double limit,
        int windowMinutes,
        DateTimeOffset now,
        long nowEpoch,
        string detail,
        bool emailEnabled,
        bool webhookEnabled,
        CancellationToken cancellationToken)
    {
        var state = await stateStore.LoadAsync(key, kind, cancellationToken).ConfigureAwait(false);
        AppAlertState next;
        AppAlertEvent? emitted = null;

        if (state.Status == AppAlertStatuses.Normal)
        {
            if (active)
            {
                var episode = state.Episode + 1;
                next = state with
                {
                    Status = AppAlertStatuses.Firing,
                    Episode = episode,
                    BreachedSinceEpoch = nowEpoch,
                    HealthySinceEpoch = null,
                    LastSeenDeadLetters = (long)value,
                    LastValue = value,
                    LastLimit = limit,
                    UpdatedAtEpoch = nowEpoch,
                    LastStartedAtEpoch = nowEpoch,
                    TriggeredValue = value,
                };
                emitted = new AppAlertEvent(
                    key.ProjectId,
                    key.Name,
                    kind,
                    AppAlertTransition.Started,
                    episode,
                    value,
                    limit,
                    windowMinutes,
                    now,
                    $"App '{key.Name}' alert started: {detail}.",
                    emailEnabled,
                    webhookEnabled);
            }
            else
            {
                next = state;
            }
        }
        else if (active)
        {
            next = state with
            {
                HealthySinceEpoch = null,
                LastSeenDeadLetters = (long)value,
                LastValue = value,
                LastLimit = limit,
                UpdatedAtEpoch = nowEpoch,
            };
        }
        else
        {
            next = state with
            {
                Status = AppAlertStatuses.Normal,
                BreachedSinceEpoch = null,
                HealthySinceEpoch = null,
                LastSeenDeadLetters = 0,
                LastValue = value,
                LastLimit = limit,
                UpdatedAtEpoch = nowEpoch,
                LastRecoveredAtEpoch = nowEpoch,
            };
            emitted = new AppAlertEvent(
                key.ProjectId,
                key.Name,
                kind,
                AppAlertTransition.Recovered,
                state.Episode,
                value,
                limit,
                windowMinutes,
                now,
                $"App '{key.Name}' alert recovered: no dead-lettered messages in the last {windowMinutes} minute(s).",
                emailEnabled,
                webhookEnabled);
        }

        if (next != state)
        {
            await stateStore.SaveAsync(next, cancellationToken).ConfigureAwait(false);
        }

        return emitted;
    }
}
