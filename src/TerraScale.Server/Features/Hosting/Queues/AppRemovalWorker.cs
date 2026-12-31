using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Hosting.Observe.CustomMetrics;
using TerraScale.Server.Features.Hosting.Observe.Traces;
using TerraScale.Server.Features.Queues;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Queues;

internal sealed partial class AppRemovalWorker(
    DocumentEngine engine,
    SystemStore system,
    ServerConfig config,
    QueueAuthority authority,
    QueueService queues,
    TimeProvider time,
    ILogger<AppRemovalWorker> logger,
    AppTraceStore? traces = null,
    CustomMetricsStore? metrics = null) : BackgroundService
{
    private readonly CoalescingSignal _wake = new(singleReader: true);
    private readonly HashSet<string> _cleared = new(StringComparer.Ordinal);
    private static readonly TimeSpan Recent = TimeSpan.FromDays(7);
    private int _restored;

    private void Changed(CommittedOpBatch batch)
    {
        if (batch.DatabaseKey == SystemStore.SystemDb && batch.Entries.Any(static entry =>
            entry.Collection is SystemStore.AppRemovalsCol or CommittedOpBatch.CollectionInvalidated))
        {
            _wake.Set();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var local = engine.AddLocalCommitListener(Changed);
        using var remote = engine.AddRemoteApplyListener(Changed);
        using var restore = engine.AddDatabaseRestoredListener(_ =>
        {
            Interlocked.Exchange(ref _restored, 1);
            _wake.Set();
        });
        while (!stoppingToken.IsCancellationRequested)
        {
            _wake.Drain();
            var complete = false;
            var all = Interlocked.Exchange(ref _restored, 0) == 1;
            if (all) { _cleared.Clear(); }
            try
            {
                complete = await SweepAsync(all, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogFailure(logger, ex.GetType().Name);
            }

            if (all && !complete) { Interlocked.Exchange(ref _restored, 1); }
            using var due = new CancellationTokenSource(complete ? TimeSpan.FromMinutes(15) : TimeSpan.FromSeconds(5), time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, due.Token);
            try { await _wake.WaitForSignalAsync(linked.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (due.IsCancellationRequested) { }
        }
    }

    private async ValueTask<bool> SweepAsync(bool all, CancellationToken ct)
    {
        string? cursor = null;
        var complete = true;
        do
        {
            var query = new QueryRequest(Sort: [new SortSpec("id")], Limit: 100, Cursor: cursor, IncludeTotal: false);
            if (await engine.QueryAsync(SystemStore.SystemDb, SystemStore.AppRemovalsCol, query, ct).ConfigureAwait(false) is not QueryResponse page)
            {
                return false;
            }

            foreach (var row in page.Items)
            {
                if (!all && row.CreatedAt < time.GetUtcNow() - Recent) { continue; }
                var project = row.Data["project_id"].GetString()!;
                if (row.Data.TryGetValue("tenant_id", out var element) && element.ValueKind == JsonValueKind.String)
                {
                    var tenant = element.GetString()!;
                    complete &= await ClearRowsAsync(project, tenant, AppJobStore.Collection, ct).ConfigureAwait(false);
                    complete &= await ClearRowsAsync(project, tenant, AppTickStore.Collection, ct).ConfigureAwait(false);
                    complete &= await ClearQueuesAsync(project, tenant, ct).ConfigureAwait(false);
                }
                else if (!_cleared.Contains(project))
                {
                    var ok = traces is null || await traces.DeleteProjectAsync(project, ct).ConfigureAwait(false) is AppTraceFlushed;
                    ok &= metrics is null || await metrics.DeleteProjectAsync(project, ct).ConfigureAwait(false) is CustomMetricsFlushed;
                    if (ok) { _cleared.Add(project); }
                    complete &= ok;
                }
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);
        return complete;
    }

    private async ValueTask<bool> ClearRowsAsync(string project, string tenant, string collection, CancellationToken ct)
    {
        var where = new FilterNode(FilterOperator.And, Children:
        [
            new FilterNode(FilterOperator.Eq, "project_id", JsonSerializer.SerializeToElement(project)),
            new FilterNode(FilterOperator.Eq, "tenant_id", JsonSerializer.SerializeToElement(tenant)),
        ]);
        var query = new QueryRequest(Where: where, Limit: 250, IncludeTotal: false);
        while (true)
        {
            var result = await engine.QueryAsync(SystemStore.SystemDb, collection, query, ct).ConfigureAwait(false);
            if (result is CollectionNotFound) { return true; }
            if (result is not QueryResponse page) { return false; }
            if (page.Items.Count == 0) { return true; }
            var ids = JsonSerializer.SerializeToElement(page.Items.Select(static item => item.Id).ToArray());
            var filter = new FilterNode(FilterOperator.And, Children: [where, new FilterNode(FilterOperator.In, "id", ids)]);
            if (await engine.DeleteManyAsync(SystemStore.SystemDb, collection, new BulkDeleteRequest(filter), ct).ConfigureAwait(false)
                is not BulkWriteResponse { Affected: > 0 }) { return false; }
            if (page.Items.Count < query.Limit) { return true; }
        }
    }

    private async ValueTask<bool> ClearQueuesAsync(string project, string tenant, CancellationToken ct)
    {
        var complete = true;
        for (var offset = 0; ; offset += 100)
        {
            if (await system.ListDatabasesAsync(project, new PageRequest(100, offset), ct).ConfigureAwait(false) is not ItemPage<DatabaseInfo> page)
            {
                return false;
            }
            foreach (var db in page.Items)
            {
                if (!DatabaseReadiness.IsReady(db) || db.IsPlatform || PlatformIdentity.IsHiddenDatabase(db.ProjectId, db.Name)
                    || !DatabaseRegions.AllowsRegion(db.Regions, config.Region)) { continue; }
                var owner = await authority.OwnerAsync(db, ct).ConfigureAwait(false);
                if (owner is null)
                {
                    complete = false;
                    continue;
                }
                if (!string.Equals(owner, config.Node, StringComparison.Ordinal)) { continue; }
                using var scope = authority.EnterScope(project, db.Id);
                var key = SystemStore.ResolveEngineKey(project, db.Name);
                string? cursor = null;
                do
                {
                    if (await engine.ListQueueNamesAsync(key, 100, cursor, ct).ConfigureAwait(false) is not QueueNamesPage names)
                    {
                        complete = false;
                        break;
                    }
                    foreach (var name in names.Names)
                    {
                        var purge = new PurgeQueueCommand(name, "ready") { RemovedTenant = tenant };
                        complete &= await queues.ExecuteAsync(key, purge, 0, ct).ConfigureAwait(false) is QueuePurged;
                    }
                    cursor = names.NextCursor;
                }
                while (cursor is not null);
            }
            if (page.NextCursor is null) { return complete; }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "App removal failed ({Reason}). Retrying persisted removals.")]
    private static partial void LogFailure(ILogger logger, string reason);
}
