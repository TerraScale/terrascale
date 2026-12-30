using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Queues;

namespace TerraScale.Server.Features.Hosting.Background;

internal sealed partial class BackgroundJobRunner(
    BackgroundAppRegistry registry,
    IBackgroundAppSource appSource,
    IBackgroundCluster cluster,
    IBackgroundInvoker invoker,
    BackgroundScheduler scheduler,
    AppJobStore jobStore,
    DocumentEngine engine,
    HostingDatabase database,
    TimeProvider time,
    BackgroundOptions options,
    ILogger logger,
    IBackgroundTenancy? tenancy = null,
    IBackgroundReleaseResolver? releaseResolver = null)
{
    private static readonly JsonElement PendingStates = JsonSerializer.SerializeToElement(
        new[] { AppJobStates.Scheduled, AppJobStates.Running });

    private readonly Lock _gate = new();
    private readonly BackgroundWakeSignal _wake = new();
    private DateTimeOffset? _nextDueWake;
    private DateTimeOffset _nextFallbackPoll;
    private bool _dirty = true;

    public void OnCommitted(CommittedOpBatch batch)
    {
        if (!string.Equals(batch.DatabaseKey, database.DatabaseKey, StringComparison.Ordinal))
        {
            return;
        }

        for (var i = 0; i < batch.Entries.Count; i++)
        {
            var entry = batch.Entries[i];
            if (string.Equals(entry.Collection, CommittedOpBatch.CollectionInvalidated, StringComparison.Ordinal)
                || (string.Equals(entry.Collection, AppJobStore.Collection, StringComparison.Ordinal)
                    && entry.Kind != OpLogKinds.DocumentDelete))
            {
                MarkDirty();
                return;
            }
        }
    }

    public void MarkDirty()
    {
        lock (_gate)
        {
            _dirty = true;
        }

        Signal();
    }

    public void Signal() => _wake.Signal();

    public async Task RunAsync(CancellationToken stoppingToken)
    {
        lock (_gate)
        {
            _nextFallbackPoll = time.GetUtcNow() + options.JobFallbackPollInterval;
        }

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var now = time.GetUtcNow();
                var shouldScan = ShouldScan(now);
                if (shouldScan)
                {
                    await ScanAndDispatchAsync(now, stoppingToken).ConfigureAwait(false);
                }

                var wait = ComputeNextWait(time.GetUtcNow());
                if (wait > TimeSpan.Zero)
                {
                    await _wake.WaitAsync(wait, time, stoppingToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private bool ShouldScan(DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_dirty)
            {
                _dirty = false;
                return true;
            }

            if (_nextDueWake is { } due && now >= due)
            {
                _nextDueWake = null;
                return true;
            }

            if (now >= _nextFallbackPoll)
            {
                _nextFallbackPoll = now + options.JobFallbackPollInterval;
                return true;
            }

            return false;
        }
    }

    private TimeSpan ComputeNextWait(DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_dirty)
            {
                return TimeSpan.Zero;
            }

            var target = _nextFallbackPoll;
            if (_nextDueWake is { } due && due < target)
            {
                target = due;
            }

            var delay = target - now;
            if (delay <= TimeSpan.Zero)
            {
                return TimeSpan.Zero;
            }

            return delay < options.MaxTimerWait ? delay : options.MaxTimerWait;
        }
    }

    private void ScheduleWake(DateTimeOffset wakeAt)
    {
        lock (_gate)
        {
            if (_nextDueWake is null || wakeAt < _nextDueWake.Value)
            {
                _nextDueWake = wakeAt;
            }
        }
    }

    private async ValueTask ScanAndDispatchAsync(DateTimeOffset now, CancellationToken stoppingToken)
    {
        var query = new QueryRequest(
            Where: new FilterNode(FilterOperator.In, "state", PendingStates),
            Sort: [new SortSpec("due_at", SortDirection.Asc)],
            Limit: options.JobScanLimit,
            IncludeTotal: false);

        if (await engine.QueryAsync(database.DatabaseKey, AppJobStore.Collection, query, stoppingToken).ConfigureAwait(false) is not QueryResponse page)
        {
            return;
        }

        if (page.Items.Count == 0)
        {
            return;
        }

        var nowMs = now.ToUnixTimeMilliseconds();
        var peers = cluster.GetPeers(options.TakeoverSilence);
        var checkedApps = new Dictionary<string, (BackgroundAppSnapshot? App, bool Owned)>(StringComparer.Ordinal);
        DateTimeOffset? nextWake = null;
        var claimedApps = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < page.Items.Count; i++)
        {
            var doc = page.Items[i];
            if (!TryReadPending(doc, out var pending))
            {
                continue;
            }

            var eligibleAt = pending.State == AppJobStates.Running && pending.LeaseUntil is { } until
                ? until
                : pending.DueAt;
            if (eligibleAt.ToUnixTimeMilliseconds() > nowMs)
            {
                if (nextWake is null || eligibleAt < nextWake.Value)
                {
                    nextWake = eligibleAt;
                }

                continue;
            }

            if (claimedApps.Contains(pending.Key.Id))
            {
                continue;
            }

            if (!checkedApps.TryGetValue(pending.Key.Id, out var status))
            {
                var snapshot = await LoadAppAsync(pending.Key, stoppingToken).ConfigureAwait(false);
                var owned = false;
                if (snapshot is not null)
                {
                    var regions = await cluster.GetAppRegionsAsync(snapshot, stoppingToken).ConfigureAwait(false);
                    owned = BackgroundOwnership.IsOwner(snapshot.Key.Id, regions, cluster.SelfNode, cluster.SelfRegion, peers);
                }

                status = (snapshot, owned);
                checkedApps[pending.Key.Id] = status;
            }

            if (!status.Owned || status.App is null)
            {
                continue;
            }

            using var reservation = scheduler.Reserve(status.App.Key.Id, status.App.Manifest.Limits.Concurrency);
            if (reservation is null)
            {
                ScheduleWake(now.AddMilliseconds(250));
                continue;
            }

            var claim = await jobStore.ClaimAsync(1, options.LeaseDuration, status.App.Key, stoppingToken).ConfigureAwait(false);
            switch (claim)
            {
                case AppJobClaimBatch batch when batch.Jobs.Count > 0:
                    claimedApps.Add(status.App.Key.Id);
                    var job = batch.Jobs[0];
                    var capturedApp = status.App;
                    reservation.Start(ct => ExecuteJobAsync(capturedApp, job, ct));
                    break;
                case AppJobClaimBatch:
                    break;
                case HostFailure failure:
                    LogJobClaimFailed(logger, status.App.Key.Id, failure.Code);
                    break;
            }
        }

        if (nextWake is { } wakeAt)
        {
            ScheduleWake(wakeAt);
        }
    }

    private async ValueTask<BackgroundAppSnapshot?> LoadAppAsync(AppKey key, CancellationToken stoppingToken)
    {
        if (registry.GetApp(key.Id) is { } cached)
        {
            return cached;
        }

        return await appSource.GetCurrentAsync(key, stoppingToken).ConfigureAwait(false) switch
        {
            AppReleaseLookupEntry entry when !entry.Release.NeedsRedeploy && entry.Release.Manifest is { ValueKind: JsonValueKind.Object } manifestEl =>
                ParseSnapshot(entry, manifestEl),
            AppReleaseLookupEntry => null,
            HostingError => null,
        };
    }

    private static BackgroundAppSnapshot? ParseSnapshot(AppReleaseLookupEntry entry, JsonElement manifestEl)
    {
        var parsed = AppManifestReader.Read(manifestEl, BackgroundAppSource.PermissiveLimits);
        return parsed switch
        {
            AppManifest manifest => new BackgroundAppSnapshot(entry.Key, entry.Release.Version, manifest, entry.UpdatedAt),
            HostingError => null,
        };
    }

    private async ValueTask ExecuteJobAsync(BackgroundAppSnapshot app, AppJobRecord job, CancellationToken stoppingToken)
    {
        try
        {
            var startedAt = time.GetTimestamp();
            AppTenant? tenant = null;
            if (!string.IsNullOrEmpty(job.TenantId) && tenancy is not null)
            {
                tenant = await tenancy.ResolveTenantAsync(app.Key, job.TenantId, stoppingToken).ConfigureAwait(false);
            }

            if (app.Manifest.Tenancy is { Required: true } tenancyBinding)
            {
                if (string.IsNullOrEmpty(job.TenantId))
                {
                    invoker.RecordFailure(app.Key, AppTrigger.Job, app.Version, AppQueueFormat.ReasonMissingTenant, 0, job.TenantId);
                    await jobStore.FailPermanentlyAsync(job.Id, job.LeaseToken!, AppQueueFormat.ReasonMissingTenant, stoppingToken).ConfigureAwait(false);
                    return;
                }

                if (tenant is null)
                {
                    invoker.RecordFailure(app.Key, AppTrigger.Job, app.Version, AppQueueFormat.ReasonTenantNotFound, 0, job.TenantId);
                    await jobStore.FailPermanentlyAsync(job.Id, job.LeaseToken!, AppQueueFormat.ReasonTenantNotFound, stoppingToken).ConfigureAwait(false);
                    return;
                }

                if (tenancy is null || !await tenancy.IsAllowedAsync(app.Key, tenancyBinding, tenant, stoppingToken).ConfigureAwait(false))
                {
                    invoker.RecordFailure(app.Key, AppTrigger.Job, app.Version, AppQueueFormat.ReasonTenantForbidden, 0, job.TenantId);
                    await jobStore.FailPermanentlyAsync(job.Id, job.LeaseToken!, AppQueueFormat.ReasonTenantForbidden, stoppingToken).ConfigureAwait(false);
                    return;
                }
            }

            else if (!string.IsNullOrEmpty(job.TenantId) && tenant is null)
            {
                await jobStore.FailPermanentlyAsync(job.Id, job.LeaseToken!, AppQueueFormat.ReasonTenantNotFound, stoppingToken).ConfigureAwait(false);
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

            if (await jobStore.ExtendLeaseAsync(job.Id, job.LeaseToken!, options.LeaseDuration, stoppingToken).ConfigureAwait(false) is not AppJobExtended)
            {
                return;
            }

            await using var renewer = new BackgroundLeaseRenewer(
                time,
                options.LeaseDuration,
                async ct => await jobStore.ExtendLeaseAsync(job.Id, job.LeaseToken!, options.LeaseDuration, ct).ConfigureAwait(false) switch
                {
                    AppJobExtended => true,
                    AppJobLeaseLost => false,
                    HostFailure => true,
                },
                stoppingToken);

            var payloadNode = job.Payload.ValueKind == JsonValueKind.Undefined
                ? null
                : JsonNode.Parse(job.Payload.GetRawText());
            var meta = JsonSerializer.SerializeToElement(new JsonObject
            {
                ["id"] = job.Id,
                ["export"] = job.Export,
                ["attempt"] = job.Attempts,
                ["payload"] = payloadNode,
                ["tenant"] = JsonSerializer.SerializeToNode(tenant, HostingJson.Options),
                ["dueAt"] = job.DueAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            });

            var result = await invoker.InvokeCurrentAsync(
                app.Key,
                AppTrigger.Job,
                user: null,
                tenant: tenant,
                new AppCall(job.Export, meta),
                renewer.WorkToken,
                job.Traceparent).ConfigureAwait(false);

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
                    if (registry.TryMarkMissingExportReported(app.Key.Id, targetVersion, job.Export, pauseTrigger: false))
                    {
                        invoker.RecordMissingExport(app.Key, AppTrigger.Job, targetVersion, job.Export, job.TenantId);
                    }
                }
                else
                {
                    invoker.RecordFailure(app.Key, AppTrigger.Job, targetVersion, errorCode, durationMs, job.TenantId);
                    if (result is AppCallOutput output
                        && BackgroundResultChecks.TryExtractAppOutputError(output, out var appCode, out var appMessage, out var appStack))
                    {
                        invoker.RecordError(
                            app.Key,
                            AppTrigger.Job,
                            targetVersion,
                            job.Export,
                            appCode,
                            appMessage,
                            appStack,
                            tenant?.Id,
                            traceId: BackgroundResultChecks.ExtractTraceId(job.Traceparent),
                            tags: new Dictionary<string, string>(1, StringComparer.Ordinal) { ["job"] = job.Id });
                    }
                }

                var failed = await jobStore.FailAsync(job.Id, job.LeaseToken!, errorCode, retryDelay: null, stoppingToken).ConfigureAwait(false);
                if (failed is AppJobRetryScheduled retry)
                {
                    ScheduleWake(retry.DueAt);
                    Signal();
                }

                return;
            }

            await jobStore.CompleteAsync(job.Id, job.LeaseToken!, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            MarkDirty();
        }
    }

    private static bool TryReadPending(StoredDocument doc, out BackgroundPendingJob pending)
    {
        if (!doc.Data.TryGetValue("project_id", out var projectEl) || projectEl.ValueKind != JsonValueKind.String
            || !doc.Data.TryGetValue("app_id", out var appIdEl) || appIdEl.ValueKind != JsonValueKind.String
            || !doc.Data.TryGetValue("due_at", out var dueEl) || dueEl.ValueKind != JsonValueKind.Number || !dueEl.TryGetInt64(out var dueMs)
            || !doc.Data.TryGetValue("state", out var stateEl) || stateEl.ValueKind != JsonValueKind.String)
        {
            pending = default!;
            return false;
        }

        var projectId = projectEl.GetString()!;
        var appId = appIdEl.GetString()!;
        var prefix = projectId + "_";
        if (!appId.StartsWith(prefix, StringComparison.Ordinal) || appId.Length <= prefix.Length)
        {
            pending = default!;
            return false;
        }

        var name = appId[prefix.Length..];
        DateTimeOffset? leaseUntil = doc.Data.TryGetValue("lease_until", out var leaseEl)
            && leaseEl.ValueKind == JsonValueKind.Number
            && leaseEl.TryGetInt64(out var leaseMs)
                ? DateTimeOffset.FromUnixTimeMilliseconds(leaseMs)
                : null;

        pending = new BackgroundPendingJob(
            doc.Id,
            new AppKey(projectId, name),
            DateTimeOffset.FromUnixTimeMilliseconds(dueMs),
            stateEl.GetString()!,
            leaseUntil);
        return true;
    }

    [LoggerMessage(EventId = 7813, Level = LogLevel.Warning, Message = "Job claim failed for app {AppId}: {Code}")]
    private static partial void LogJobClaimFailed(ILogger logger, string appId, string code);
}
