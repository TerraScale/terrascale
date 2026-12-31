using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Infrastructure;

public sealed partial class SystemStore
{
    private static DatabaseFork? ReadFork(JsonElement value)
    {
        var fork = value.Deserialize<DatabaseFork>(ServerJson.Options);
        return fork is not null && value.TryGetProperty("previewOwner", out var owner)
            ? fork with { PreviewOwner = owner.GetString() }
            : fork;
    }

    private static JsonElement StoreFork(DatabaseFork fork) => JsonSerializer.SerializeToElement(new
    {
        fork.Source, fork.Label, fork.State, fork.DocumentsCopied, fork.StartedAt, fork.Error, fork.DocumentsTotal, fork.PreviewOwner,
    }, ServerJson.Options);

    internal async IAsyncEnumerable<DatabaseInfo> ListPreviewForksAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var filter = new FilterNode(FilterOperator.Gt, "fork_node", ToElement(""));
        string? cursor = null;
        do
        {
            var found = await engine.QueryAsync(SystemDb, DatabasesCol, new QueryRequest(Where: filter, Limit: 100, Cursor: cursor, IncludeTotal: false), ct);
            if (found is not QueryResponse page)
            {
                yield break;
            }
            foreach (var doc in page.Items)
            {
                if (ToDatabaseInfo(doc) is { Fork.PreviewOwner: not null } db)
                {
                    yield return db;
                }
            }
            cursor = page.NextCursor;
        }
        while (cursor is not null);
    }

    internal async ValueTask<DatabaseDeleteOutcome> DeletePreviewForkAsync(DatabaseInfo db, CancellationToken ct) =>
        await GetDatabaseByIdAsync(db.ProjectId, db.Id, ct) switch
        {
            DatabaseInfo { Fork: { State: "ready", PreviewOwner: { } owner } } current when current.Name == db.Name && owner == db.Fork?.PreviewOwner =>
                await RemoveDatabaseAsync(db.ProjectId, current, ct),
            DatabaseInfo => new SystemConflict("The preview database changed or is still copying."),
            SystemNotFound missing => missing,
            SystemStorageError failure => failure,
        };

    internal static DatabaseInfo ToDatabaseInfo(StoredDocument doc)
    {
        var projectId = GetString(doc, "project_id");
        var name = GetString(doc, "name");
        return new(doc.Id, projectId, name, doc.CreatedAt)
        {
            IsPlatform = PlatformIdentity.IsProtectedDatabase(projectId, name),
            Regions = GetStringArray(doc, RegionsField),
            Fork = doc.Data.TryGetValue("fork", out var fork) ? ReadFork(fork) : null,
            ForkNode = GetOptionalString(doc, "fork_node"),
            ForkSequence = long.TryParse(GetOptionalString(doc, "fork_sequence"), CultureInfo.InvariantCulture, out var sequence) ? sequence : 0,
            ForkHlc = long.TryParse(GetOptionalString(doc, "fork_hlc"), CultureInfo.InvariantCulture, out var hlc) ? hlc : 0,
            Use = GetOptionalString(doc, UseField),
            Consistency = GetOptionalString(doc, ConsistencyField) is { } consistency && Features.Consistency.DatabaseConsistency.IsKnown(consistency)
                ? consistency
                : Features.Consistency.DatabaseConsistency.Eventual,
            ConsistencyEpoch = doc.Data.TryGetValue(ConsistencyEpochField, out var changed) && changed.ValueKind == JsonValueKind.Number && changed.TryGetInt64(out var epoch) ? epoch : 0,
            IsUserPool = string.Equals(GetOptionalString(doc, KindField), Features.UserPools.PoolNames.Kind, StringComparison.Ordinal),
            Tenant = GetOptionalString(doc, "tenant_id") is { Length: > 0 } tenantId
                ? new TenantDatabaseBinding(
                    tenantId,
                    GetString(doc, "tenant_name"),
                    GetString(doc, "tenant_environment"),
                    GetString(doc, "tenant_service"),
                    GetOptionalString(doc, "tenant_template"),
                    doc.Data.TryGetValue("tenant_version", out var version) && version.ValueKind == JsonValueKind.Number && version.TryGetInt32(out var value) ? value : null,
                    GetString(doc, "tenant_state"))
                : null,
        };
    }

    internal static readonly TimeSpan ForkLifetime = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan OrphanAge = ForkLifetime + TimeSpan.FromMinutes(15);

    private string ForkExpiry() => timeProvider.GetUtcNow().AddMinutes(2).ToString("O", CultureInfo.InvariantCulture);

    private async ValueTask<DatabaseInfo> ResolveForkAsync(DatabaseInfo db, AuthCacheEpoch epoch, CancellationToken ct)
    {
        if (db.Fork is { State: "ready" } fork && db.ForkNode is { } node && node != engine.NodeId && db.ForkSequence > 0
            && Features.Databases.DatabaseRegions.AllowsRegion(db.Regions, config.Region))
        {
            var cursor = await engine.GetPeerCursorAsync(ResolveEngineKey(db.ProjectId, db.Name), node, ct);
            if (cursor is not long applied || applied < db.ForkSequence)
            {
                return db with { Fork = fork with { State = "copying" } };
            }
        }

        return DatabaseReadiness.IsReady(db) ? authCache.RememberDatabase(db, epoch) : db;
    }

    internal async ValueTask<DatabaseLookupOutcome> RunningForkAsync(string projectId, string? previewOwner, CancellationToken ct)
    {
        var filter = new FilterNode(FilterOperator.And, Children:
        [
            new(FilterOperator.Eq, "project_id", ToElement(projectId)),
            new(FilterOperator.Gt, "fork_lease", ToElement("0")),
        ]);
        string? cursor = null;
        var cutoff = timeProvider.GetUtcNow() - OrphanAge;
        do
        {
            var found = await engine.QueryAsync(SystemDb, DatabasesCol, new QueryRequest(Where: filter, Limit: 50, Cursor: cursor, IncludeTotal: false), ct);
            if (found is not QueryResponse page)
            {
                return new SystemStorageError("Could not check running copies.");
            }

            foreach (var doc in page.Items)
            {
                var db = ToDatabaseInfo(doc);
                if (db.Fork is { State: "copying" } fork && fork.StartedAt > cutoff
                    && (previewOwner is null || fork.PreviewOwner != previewOwner))
                {
                    return db;
                }
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);

        return new SystemNotFound("No copy is running.");
    }

    internal async ValueTask<bool> ChangeForkAsync(DatabaseInfo db, DatabaseFork next, long sequence, CancellationToken ct, long hlc = 0)
    {
        var found = await engine.GetDocumentAsync(SystemDb, DatabasesCol, db.Id, cancellationToken: ct);
        if (found is not StoredDocument doc || ToDatabaseInfo(doc) is not { Fork: { State: "copying" } current } record
            || record.ForkNode != engine.NodeId || record.Name != db.Name || current.StartedAt != next.StartedAt)
        {
            return false;
        }

        return await WriteForkAsync(doc, next, sequence, ct, hlc);
    }

    private async ValueTask<bool> WriteForkAsync(StoredDocument doc, DatabaseFork next, long sequence, CancellationToken ct, long hlc = 0)
    {
        if (next.State != "failed" && timeProvider.GetUtcNow() >= next.StartedAt + ForkLifetime)
        {
            return false;
        }

        var patch = BuildJson(new Dictionary<string, object?>
        {
            ["fork"] = StoreFork(next),
            ["fork_lease"] = next.State == "ready" ? null : next.State == "failed" ? "-" : ForkExpiry(),
            ["fork_sequence"] = sequence.ToString(CultureInfo.InvariantCulture),
            ["fork_hlc"] = hlc.ToString(CultureInfo.InvariantCulture),
        });
        return await engine.UpdateDocumentConditionalAsync(SystemDb, DatabasesCol, doc.Id, patch, true,
            doc.UpdatedAt.ToString("O", CultureInfo.InvariantCulture), ct) is StoredDocument;
    }

    internal async ValueTask SweepForksAsync(ReplicationCoordinator coordinator, Func<string, bool> isActive, CancellationToken ct)
    {
        var filter = new FilterNode(FilterOperator.And, Children:
        [
            new(FilterOperator.Gt, "fork_lease", ToElement("")),
            new(FilterOperator.Lt, "fork_lease", ToElement(timeProvider.GetUtcNow().ToString("O", CultureInfo.InvariantCulture))),
        ]);
        var found = await engine.QueryAsync(SystemDb, DatabasesCol, new QueryRequest(Where: filter, Sort: [new SortSpec("fork_lease")], Limit: 50, IncludeTotal: false), ct);
        if (found is not QueryResponse page)
        {
            return;
        }

        foreach (var doc in page.Items)
        {
            var db = ToDatabaseInfo(doc);
            if (isActive(db.Id) || db.Fork is not { State: "copying" or "failed" } fork)
            {
                continue;
            }

            if (db.ForkNode != engine.NodeId)
            {
                if (fork.StartedAt + OrphanAge > timeProvider.GetUtcNow() || !coordinator.HearsEveryPeer()
                    || string.IsNullOrEmpty(db.ForkNode)
                    || await coordinator.CatchUpDatabaseRecordAsync(db.ProjectId, db.Name, static _ => ValueTask.FromResult(false), ct) is PeersUndecided)
                {
                    continue;
                }
                if (await engine.GetDocumentAsync(SystemDb, DatabasesCol, db.Id, cancellationToken: ct) is not StoredDocument refreshed
                    || refreshed.UpdatedAt != doc.UpdatedAt || ToDatabaseInfo(refreshed).Fork?.State != fork.State)
                {
                    continue;
                }
            }

            if (fork.State == "copying" && !await WriteForkAsync(doc, fork with { State = "failed", Error = "Copy interrupted. Start a new copy." }, 0, ct))
            {
                continue;
            }

            await RemoveDatabaseAsync(db.ProjectId, db, ct);
        }
    }
}
