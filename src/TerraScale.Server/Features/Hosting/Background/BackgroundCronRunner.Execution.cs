using System.Globalization;
using System.Text.Json;
using TerraScale.Engine.Query;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Queues;

namespace TerraScale.Server.Features.Hosting.Background;

internal sealed partial class BackgroundCronRunner
{
    private async ValueTask EnqueueTenantTasksAsync(
        CronEntry entry,
        DateTimeOffset slot,
        AppTenancyBinding tenancyBinding,
        CancellationToken stoppingToken)
    {
        if (tenancy is null)
        {
            return;
        }

        var tenants = await tenancy.ListActiveTenantsWithFeatureAsync(entry.App.Key, tenancyBinding, stoppingToken).ConfigureAwait(false);
        if (tenants.Count == 0)
        {
            return;
        }

        var nextSlot = entry.Schedule.Next(slot);
        var interval = nextSlot is { } n ? n - slot : options.CronTenantSpreadWindow;
        var halfInterval = TimeSpan.FromTicks(Math.Max(0, interval.Ticks / 2));
        var spreadWindow = halfInterval < options.CronTenantSpreadWindow ? halfInterval : options.CronTenantSpreadWindow;
        var baseTime = time.GetUtcNow();

        lock (_gate)
        {
            for (var i = 0; i < tenants.Count; i++)
            {
                var tenant = tenants[i];
                var offset = ComputeTenantSpreadOffset(entry.App.Key.Id, entry.Binding.Name, tenant.Id, slot, spreadWindow);
                var runAt = baseTime + offset;
                _tenantHeap.Enqueue(new TenantCronTask(entry, slot, tenant, tenancyBinding, runAt), runAt);
            }
        }
    }

    private async ValueTask ProcessDueTenantTasksAsync(DateTimeOffset now, CancellationToken stoppingToken)
    {
        List<TenantCronTask>? batch = null;
        lock (_gate)
        {
            var limit = Math.Max(1, options.MaxTenantCronBatch);
            while (_tenantHeap.TryPeek(out var head, out var runAt) && runAt <= now && (batch?.Count ?? 0) < limit)
            {
                _tenantHeap.Dequeue();
                if (!head.Entry.Active)
                {
                    continue;
                }

                batch ??= [];
                batch.Add(head);
            }
        }

        if (batch is null)
        {
            return;
        }

        var peers = cluster.GetPeers(options.TakeoverSilence);
        for (var i = 0; i < batch.Count; i++)
        {
            var task = batch[i];
            if (!task.Entry.Active)
            {
                continue;
            }

            if (task.Tenancy is { } binding && (tenancy is null ||
                !await tenancy.IsAllowedAsync(task.Entry.App.Key, binding, task.Tenant, stoppingToken).ConfigureAwait(false)))
            {
                continue;
            }

            var regions = await cluster.GetAppRegionsAsync(task.Entry.App, stoppingToken).ConfigureAwait(false);
            if (BackgroundOwnership.IsOwner(task.Entry.App.Key.Id, regions, cluster.SelfNode, cluster.SelfRegion, peers))
            {
                await DispatchAsync(task, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    private void Retry(TenantCronTask task)
    {
        var delay = TimeSpan.FromSeconds(1 << Math.Min(task.Retries, 5));
        var next = time.GetUtcNow() + delay;
        var cutoff = task.Slot + options.MaxCronCatchUp;
        if (next > cutoff) { next = cutoff; }
        lock (_gate)
        {
            _tenantHeap.Enqueue(task with { RunAt = next, Retries = task.Retries + 1 }, next);
        }
    }

    private async ValueTask DispatchAsync(TenantCronTask task, CancellationToken ct)
    {
        var entry = task.Entry;
        if (task.Slot + options.MaxCronCatchUp <= time.GetUtcNow())
        {
            LogSlotExpired(logger, entry.App.Key.Id, entry.Binding.Name, task.Slot, task.Retries);
            return;
        }

        var targetVersion = await ResolveVersionAsync(entry.App, task.Tenant, ct).ConfigureAwait(false);
        if (registry.IsExportPaused(entry.App.Key.Id, targetVersion, entry.Binding.Export)) { return; }
        using var reservation = scheduler.Reserve(entry.App.Key.Id, entry.App.Manifest.Limits.Concurrency);
        if (reservation is null || (task.Tenant is null && entry.InFlight))
        {
            Retry(task);
            return;
        }

        var claim = await tickStore.ClaimAsync(entry.App.Key, entry.Binding.Name, task.Slot,
            options.LeaseDuration, cluster.SelfNode, options.MaxCronAttempts, task.Tenant?.Id, ct).ConfigureAwait(false);
        switch (claim)
        {
            case AppTickClaimed won:
                if (task.Tenant is null) { entry.InFlight = true; }
                else { Interlocked.Increment(ref _tenantDispatched); }
                reservation.Start(token => ExecuteTickAsync(entry, won.Tick, task.Tenant, targetVersion, token));
                break;
            case AppTickAlreadyClaimed or AppTickExhausted:
                break;
            case HostFailure failure:
                LogTickClaimFailed(logger, entry.App.Key.Id, entry.Binding.Name, failure.Code);
                Retry(task);
                break;
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Cron {App}/{Cron} slot {Slot} expired after {Retries} retries without a durable claim.")]
    private static partial void LogSlotExpired(ILogger logger, string app, string cron, DateTimeOffset slot, int retries);

    private async ValueTask<string> ResolveVersionAsync(
        BackgroundAppSnapshot app,
        AppTenant? tenant,
        CancellationToken cancellationToken)
    {
        if (releaseResolver is null)
        {
            return app.Version;
        }

        return await releaseResolver.ResolveAsync(app.Key, tenant, cancellationToken).ConfigureAwait(false) switch
        {
            AppReleaseLookupEntry found => found.Release.Version,
            HostingError => app.Version,
        };
    }

    private async ValueTask ExecuteTickAsync(
        CronEntry entry,
        AppTickRecord tick,
        AppTenant? tenant,
        string targetVersion,
        CancellationToken stoppingToken)
    {
        try
        {
            if (!entry.Active)
            {
                await tickStore.FailAsync(tick.Id, tick.LeaseToken!, "cron_removed", stoppingToken).ConfigureAwait(false);
                return;
            }

            if (await tickStore.ExtendLeaseAsync(tick.Id, tick.LeaseToken!, options.LeaseDuration, stoppingToken).ConfigureAwait(false) is not AppTickExtended)
            {
                return;
            }

            var startedAt = time.GetTimestamp();
            await using var renewer = new BackgroundLeaseRenewer(
                time,
                options.LeaseDuration,
                async ct => await tickStore.ExtendLeaseAsync(tick.Id, tick.LeaseToken!, options.LeaseDuration, ct).ConfigureAwait(false) switch
                {
                    AppTickExtended => true,
                    AppTickLeaseLost => false,
                    HostFailure => true,
                },
                stoppingToken);

            var meta = JsonSerializer.SerializeToElement(new
            {
                name = entry.Binding.Name,
                scheduledAt = tick.SlotAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                attempt = tick.Attempts,
                tenant,
            }, HostingJson.Options);

            var result = await invoker.InvokeCurrentAsync(
                entry.App.Key,
                AppTrigger.Cron,
                user: null,
                tenant: tenant,
                new AppCall(entry.Binding.Export, meta),
                renewer.WorkToken).ConfigureAwait(false);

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
                    if (registry.TryMarkMissingExportReported(entry.App.Key.Id, targetVersion, entry.Binding.Export, pauseTrigger: true))
                    {
                        invoker.RecordMissingExport(entry.App.Key, AppTrigger.Cron, targetVersion, entry.Binding.Export, tenant?.Id);
                    }
                }
                else
                {
                    invoker.RecordFailure(entry.App.Key, AppTrigger.Cron, targetVersion, errorCode, durationMs, tenant?.Id);
                    if (result is AppCallOutput output
                        && BackgroundResultChecks.TryExtractAppOutputError(output, out var appCode, out var appMessage, out var appStack))
                    {
                        invoker.RecordError(
                            entry.App.Key,
                            AppTrigger.Cron,
                            targetVersion,
                            entry.Binding.Export,
                            appCode,
                            appMessage,
                            appStack,
                            tenant?.Id,
                            traceId: null,
                            tags: new Dictionary<string, string>(1, StringComparer.Ordinal) { ["cron"] = entry.Binding.Name });
                    }
                }

                await tickStore.FailAsync(tick.Id, tick.LeaseToken!, errorCode, stoppingToken).ConfigureAwait(false);
                return;
            }

            await tickStore.CompleteAsync(tick.Id, tick.LeaseToken!, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            if (tenant is null)
            {
                entry.InFlight = false;
            }
        }
    }

    private async ValueTask MaybeRecoverExpiredAsync(DateTimeOffset now, CancellationToken stoppingToken)
    {
        lock (_gate)
        {
            if (now < _nextRecoveryUtc)
            {
                return;
            }

            _nextRecoveryUtc = now + options.LeaseDuration;
        }

        var floor = now - options.MaxCronCatchUp;
        await tickStore.CloseExpiredAsync(floor, stoppingToken).ConfigureAwait(false);
        var where = new FilterNode(
            FilterOperator.And,
            Children:
            [
                new FilterNode(FilterOperator.Gte, "slot_at", JsonSerializer.SerializeToElement(floor.ToUnixTimeMilliseconds())),
                new FilterNode(FilterOperator.Eq, "state", JsonSerializer.SerializeToElement(AppTickStates.Running)),
                new FilterNode(FilterOperator.Lte, "lease_until", JsonSerializer.SerializeToElement(now.ToUnixTimeMilliseconds())),
            ]);
        var query = new QueryRequest(
            Where: where,
            Sort: [new SortSpec("lease_until", SortDirection.Asc)],
            Limit: options.CronRecoveryBatch,
            IncludeTotal: false);

        string? cursor = null;
        do
        {
            if (await engine.QueryAsync(database.DatabaseKey, AppTickStore.Collection, query with { Cursor = cursor }, stoppingToken).ConfigureAwait(false) is not QueryResponse page)
            {
                return;
            }

            var peers = cluster.GetPeers(options.TakeoverSilence);
            for (var i = 0; i < page.Items.Count; i++)
            {
                var item = page.Items[i];
                if (!item.Data.TryGetValue("app_id", out var appIdEl) || appIdEl.ValueKind != JsonValueKind.String
                    || !item.Data.TryGetValue("cron", out var cronEl) || cronEl.ValueKind != JsonValueKind.String
                    || !item.Data.TryGetValue("slot_at", out var slotEl) || slotEl.ValueKind != JsonValueKind.Number || !slotEl.TryGetInt64(out var slotMs))
                {
                    continue;
                }

                var appId = appIdEl.GetString()!;
                var cronName = cronEl.GetString()!;
                CronEntry? entry;
                lock (_gate)
                {
                    _entries.TryGetValue((appId, cronName), out entry);
                }

                if (entry is null || !entry.Active || entry.InFlight)
                {
                    continue;
                }

                var regions = await cluster.GetAppRegionsAsync(entry.App, stoppingToken).ConfigureAwait(false);
                if (!BackgroundOwnership.IsOwner(entry.App.Key.Id, regions, cluster.SelfNode, cluster.SelfRegion, peers))
                {
                    continue;
                }

                var slot = DateTimeOffset.FromUnixTimeMilliseconds(slotMs);
                if (slot < now - options.MaxCronCatchUp)
                {
                    continue;
                }

                var tenantId = item.Data.TryGetValue("tenant_id", out var tidEl) && tidEl.ValueKind == JsonValueKind.String
                    ? tidEl.GetString()
                    : null;
                AppTenant? tenant = null;
                if (!string.IsNullOrEmpty(tenantId))
                {
                    tenant = tenancy is null ? null : await tenancy.ResolveTenantAsync(entry.App.Key, tenantId, stoppingToken).ConfigureAwait(false);
                }

                if (tenantId is not null && tenant is null) { continue; }
                if (entry.App.Manifest.Tenancy is { Required: true } tenancyBinding)
                {
                    if (tenancy is null || !await tenancy.IsAllowedAsync(entry.App.Key, tenancyBinding, tenant, stoppingToken).ConfigureAwait(false))
                    {
                        continue;
                    }
                }

                using var reservation = scheduler.Reserve(entry.App.Key.Id, entry.App.Manifest.Limits.Concurrency);
                if (reservation is null) { continue; }
                var targetVersion = await ResolveVersionAsync(entry.App, tenant, stoppingToken).ConfigureAwait(false);
                if (registry.IsExportPaused(entry.App.Key.Id, targetVersion, entry.Binding.Export)) { continue; }
                if (await tickStore.ClaimAsync(entry.App.Key, cronName, slot, options.LeaseDuration,
                    cluster.SelfNode, options.MaxCronAttempts, tenantId, stoppingToken).ConfigureAwait(false) is AppTickClaimed won)
                {
                    if (tenant is null) { entry.InFlight = true; }
                    reservation.Start(ct => ExecuteTickAsync(entry, won.Tick, tenant, targetVersion, ct));
                }
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);
    }

    private async ValueTask MaybeCleanupAsync(DateTimeOffset now, CancellationToken stoppingToken)
    {
        lock (_gate)
        {
            if (now < _nextCleanupUtc)
            {
                return;
            }

            _nextCleanupUtc = now + options.TickCleanupInterval;
        }

        var peers = cluster.GetPeers(options.TakeoverSilence);
        var isCleanupNode = true;
        for (var i = 0; i < peers.Count; i++)
        {
            var peer = peers[i];
            if ((peer.Reachable || !peer.SilentPastThreshold) && string.CompareOrdinal(peer.Node, cluster.SelfNode) < 0)
            {
                isCleanupNode = false;
                break;
            }
        }

        if (!isCleanupNode)
        {
            return;
        }

        _ = await tickStore.CleanupAsync(options.TickRetention, cancellationToken: stoppingToken).ConfigureAwait(false);
    }

    [LoggerMessage(EventId = 7811, Level = LogLevel.Warning, Message = "Cron tick claim failed for app {AppId} cron {CronName}: {Code}")]
    private static partial void LogTickClaimFailed(ILogger logger, string appId, string cronName, string code);
}
