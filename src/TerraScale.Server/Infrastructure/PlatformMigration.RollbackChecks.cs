using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Storage;

namespace TerraScale.Server.Infrastructure;

public sealed partial class PlatformMigrator
{
    private const string DeletedAccountPrefix = "d_";
    private const string DeletedAccountKind = "deleted";
    private const string AuthLedgerCollection = "auth_ledger";

    private static readonly (string Id, string Name, string Store)[] SplitOnlyHandles =
    [
        (PlatformMigrationLayout.ReservedAuthDatabaseId, PlatformMigrationLayout.ReservedAuthDatabaseName, PlatformMigrationLayout.AuthDb),
        (PlatformMigrationLayout.ReservedDashboardDatabaseId, PlatformMigrationLayout.ReservedDashboardDatabaseName, PlatformMigrationLayout.DashboardDb),
    ];

    private async ValueTask<MigrationCheck> RemoveSplitOnlyHandlesAsync(SnapshotRecord? systemArchive, CancellationToken cancellationToken)
    {
        var removed = new List<string>();
        foreach (var (id, name, store) in SplitOnlyHandles)
        {
            var found = await RollbackStage.GetDocumentAsync(PlatformMigrationLayout.SystemDb, PlatformMigrationLayout.DatabasesCollection, id, cancellationToken: cancellationToken);
            var problem = found switch
            {
                StoredDocument document when string.Equals(ReadString(document, "project_id"), PlatformMigrationLayout.ReservedProjectId, StringComparison.Ordinal)
                    && string.Equals(ReadString(document, "name"), name, StringComparison.Ordinal) => await DeleteHandleAsync(id, cancellationToken),
                StoredDocument document => $"databases/{id} is reserved for the {store} handle but names project '{ReadString(document, "project_id")}' database '{ReadString(document, "name")}'",
                DocumentNotFound => null,
                CollectionNotFound => null,
                EngineValidationFailure invalid => invalid.Message,
                StorageFailure failure => failure.Detail,
            };
            if (problem is not null)
            {
                return Fail("platform_handles", problem);
            }

            if (found is StoredDocument)
            {
                removed.Add($"databases/{id} ({name} -> {store})");
            }
        }

        return Pass("platform_handles", removed.Count == 0
            ? "no catalog row names a split-only platform database"
            : $"removed {string.Join(", ", removed)} from the legacy copy because the legacy layout serves no such database; "
                + $"the rows stay in the split archive {systemArchive?.File ?? "of this run"} and the split server recreates them");
    }

    private async ValueTask<string?> DeleteHandleAsync(string id, CancellationToken cancellationToken) =>
        await RollbackStage.DeleteDocumentAsync(PlatformMigrationLayout.SystemDb, PlatformMigrationLayout.DatabasesCollection, id, cancellationToken) switch
        {
            DocumentDeleted => null,
            DocumentNotFound => null,
            CollectionNotFound missing => $"{missing.Name} is missing",
            ForeignKeyFailure foreignKey => $"databases/{id} is still referenced: {foreignKey.Detail}",
            StorageFailure failure => failure.Detail,
        };

    private async ValueTask<MigrationCheck> KeptDashboardCheckAsync(bool dashboardPresent, SnapshotRecord? archive, CancellationToken cancellationToken)
    {
        if (!dashboardPresent)
        {
            return Pass("kept_dashboard", $"{PlatformMigrationLayout.DashboardDb} was never installed");
        }

        var (collections, failure) = Split(await ListCollectionsAsync(Live, PlatformMigrationLayout.DashboardDb, cancellationToken));
        if (failure is not null)
        {
            return Fail("kept_dashboard", failure);
        }

        var counts = new List<string>();
        foreach (var collection in collections)
        {
            var (count, countFailure) = Split(await CountAsync(Live, PlatformMigrationLayout.DashboardDb, collection.Name, cancellationToken));
            if (countFailure is not null)
            {
                return Fail("kept_dashboard", countFailure);
            }

            counts.Add($"{collection.Name} {Count(count)}");
        }

        return Pass("kept_dashboard", counts.Count == 0
            ? $"{PlatformMigrationLayout.DashboardDb} is empty and kept untouched"
            : $"{PlatformMigrationLayout.DashboardDb} is kept untouched with {string.Join(", ", counts)} documents and archived as {archive?.File ?? "part of this run"}; "
                + "the legacy layout has no catalog handle for it, so archive it before another migration");
    }

    private async ValueTask<MigrationCheck> DeletedAccountsCheckAsync(bool systemIsSplit, IReadOnlyList<CollectionComparison> comparisons, CancellationToken cancellationToken)
    {
        var deletions = new List<string>();
        var cursor = new DocumentCursor(RollbackStage, PlatformMigrationLayout.SystemDb, AuthLedgerCollection, _options.BatchSize);
        while (true)
        {
            var (document, failure) = Unpack(await cursor.NextAsync(cancellationToken));
            if (failure is not null)
            {
                return Fail("deleted_accounts", failure);
            }

            if (document is null)
            {
                break;
            }

            if (document.Id.StartsWith(DeletedAccountPrefix, StringComparison.Ordinal)
                && string.Equals(ReadString(document, "kind"), DeletedAccountKind, StringComparison.Ordinal))
            {
                deletions.Add(document.Id[DeletedAccountPrefix.Length..]);
            }
        }

        if (deletions.Count == 0)
        {
            return Pass("deleted_accounts", "no account deletion is recorded");
        }

        var (users, usersFailure) = Split(await CollectIdsAsync(RollbackStage, PlatformMigrationLayout.SystemDb, PlatformMigrationLayout.UsersCollection, cancellationToken));
        if (usersFailure is not null)
        {
            return Fail("deleted_accounts", usersFailure);
        }

        var erased = deletions.Where(user => !users.Contains(user)).ToHashSet(StringComparer.Ordinal);
        var leftovers = new List<string>();
        (DocumentEngine Engine, bool InSplit)[] sources = systemIsSplit ? [(Live, true), (RollbackStage, false)] : [(RollbackStage, false)];
        foreach (var (collection, field, _) in PlatformMigrationLayout.OwnershipFields.Where(static entry => entry.Target == PlatformMigrationLayout.UsersCollection))
        {
            foreach (var (engine, split) in sources)
            {
                var databaseKey = split ? PlatformMigrationLayout.SplitStoreFor(collection) : PlatformMigrationLayout.SystemDb;
                foreach (var chunk in erased.Order(StringComparer.Ordinal).Chunk(QueryLimits.MaxInValues))
                {
                    if (await ErasedReferencesAsync(engine, databaseKey, collection, field, chunk, cancellationToken) is { } problem)
                    {
                        leftovers.Add(split
                            ? $"{problem} in the split stores; the legacy layout would cascade these rows away, so erase them through the split server before rolling back"
                            : $"{problem} in the legacy copy");
                        break;
                    }
                }
            }
        }

        var ledger = comparisons.FirstOrDefault(static comparison => string.Equals(comparison.Collection, AuthLedgerCollection, StringComparison.Ordinal));
        if (ledger is not { } matched || !matched.Matches)
        {
            leftovers.Add("the deletion records differ from the split auth ledger");
        }

        var pending = deletions.Count - erased.Count;
        return leftovers.Count == 0
            ? Pass("deleted_accounts", $"{Count(deletions.Count)} deletion records kept; {Count(erased.Count)} accounts are erased with no owned rows left"
                + (pending == 0 ? string.Empty : $"; {Count(pending)} accounts await erasure exactly as in the split stores"))
            : Fail("deleted_accounts", string.Join("; ", leftovers));
    }

    private static async ValueTask<string?> ErasedReferencesAsync(
        DocumentEngine engine,
        string databaseKey,
        string collection,
        string field,
        string[] erased,
        CancellationToken cancellationToken)
    {
        var query = new QueryRequest(
            Where: new FilterNode(FilterOperator.In, field, JsonSerializer.SerializeToElement(erased, ServerJson.Options)),
            Select: ["id"],
            Limit: SampleLimit,
            IncludeTotal: false);
        return await engine.QueryAsync(databaseKey, collection, query, cancellationToken) switch
        {
            QueryResponse { Items.Count: 0 } => null,
            QueryResponse page => $"{databaseKey}.{collection}.{field} still names erased accounts in {string.Join(", ", page.Items.Select(item => $"{collection}/{item.Id}"))}",
            CollectionNotFound => null,
            EngineValidationFailure invalid => invalid.Message,
            StorageFailure storage => storage.Detail,
        };
    }
}
