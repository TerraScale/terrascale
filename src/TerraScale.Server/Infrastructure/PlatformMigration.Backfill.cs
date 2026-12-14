using System.Globalization;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;

namespace TerraScale.Server.Infrastructure;

public sealed partial class PlatformMigrator
{
    public const string MigrationOrigin = "platform-migration";

    private readonly union VersionsRead(IReadOnlyList<VersionedDocument>, StepFailure);

    public async ValueTask<MigrationOutcome> BackfillAsync(CancellationToken cancellationToken) =>
        await RunAsync(
            Open("backfill", static journal =>
                journal.Phase is MigrationPhase.Snapshotted or MigrationPhase.Backfilled
                    ? null
                    : $"Backfill needs a rehearsed snapshot and runs before verification; the run is {journal.Phase}."),
            journal => BackfillCoreAsync(journal, cancellationToken));

    private async ValueTask<MigrationOutcome> BackfillCoreAsync(MigrationJournal journal, CancellationToken cancellationToken)
    {
        var listed = await ListCollectionsAsync(Rehearsal, PlatformMigrationLayout.SystemDb, cancellationToken);
        var (collections, listFailure) = Split(listed);
        if (listFailure is not null)
        {
            return new MigrationFailed("backfill", listFailure);
        }

        var ordered = DependencyOrder(collections);
        foreach (var collection in ordered)
        {
            if (await EnsureTargetCollectionAsync(Staging, collection, cancellationToken) is { } schemaFailure)
            {
                return new MigrationFailed("backfill", schemaFailure);
            }
        }

        var current = journal.Backfill.Count > 0
            ? journal
            : journal with
            {
                Backfill = ordered
                    .Select(static collection => new BackfillCursor(collection.Name, PlatformMigrationLayout.SplitStoreFor(collection.Name), null, 0, false))
                    .ToArray(),
            };
        for (var index = 0; index < current.Backfill.Count; index++)
        {
            while (!current.Backfill[index].Done)
            {
                var advanced = await BackfillPageAsync(current.RunId, current.Backfill[index], cancellationToken);
                var (cursor, pageFailure) = Split(advanced);
                if (cursor is null)
                {
                    _ = SaveJournal(current);
                    return new MigrationFailed("backfill", pageFailure ?? current.Backfill[index].Collection);
                }

                var cursors = current.Backfill.ToArray();
                cursors[index] = cursor;
                current = current with { Backfill = cursors };
                if (SaveJournal(current) is { } saveFailure)
                {
                    return new MigrationFailed("backfill", $"The journal could not be saved: {saveFailure}");
                }
            }
        }

        var settled = new List<MigrationCheck>();
        foreach (var databaseKey in (string[])[PlatformMigrationLayout.AuthDb, PlatformMigrationLayout.SystemDb])
        {
            settled.Add(await SettleDeferredAsync(Staging, databaseKey, cancellationToken));
        }

        if (!settled.All(static check => check.Passed))
        {
            return Report("backfill", current, settled);
        }

        var copied = current.Backfill.Sum(static cursor => cursor.Copied);
        var done = current with { Phase = MigrationPhase.Backfilled };
        return Commit(
            "backfill",
            done,
            $"Copied {copied} documents from snapshot seq {journal.LatestSnapshot?.LastSeq ?? 0}.",
            [
                .. settled,
                .. done.Backfill.Select(static cursor => Pass(
                    $"backfill:{cursor.Collection}",
                    $"{cursor.Copied.ToString(CultureInfo.InvariantCulture)} documents into {cursor.TargetDb}")),
            ]);
    }

    private readonly union CursorRead(BackfillCursor, StepFailure);

    private async ValueTask<CursorRead> BackfillPageAsync(string runId, BackfillCursor cursor, CancellationToken cancellationToken)
    {
        var page = await ReadPageAsync(Rehearsal, PlatformMigrationLayout.SystemDb, cursor.Collection, cursor.LastId, _options.BatchSize, cancellationToken);
        var (documents, failure) = Split(page);
        if (failure is not null)
        {
            return new StepFailure(failure);
        }

        if (documents.Count == 0)
        {
            return cursor with { Done = true };
        }

        var versions = await ReadVersionsAsync(Rehearsal, PlatformMigrationLayout.SystemDb, cursor.Collection, documents, cancellationToken);
        var (versioned, versionFailure) = Split(versions);
        if (versionFailure is not null)
        {
            return new StepFailure(versionFailure);
        }

        var byId = versioned.ToDictionary(static item => item.Document.Id, static item => item.Version, StringComparer.Ordinal);
        var stamp = Timestamp(_time.GetUtcNow());
        var entries = documents
            .Select((document, offset) => new OpLogEntry(
                cursor.Copied + offset + 1,
                $"pm:{runId}:{cursor.Collection}:{document.Id}",
                byId.GetValueOrDefault(document.Id)?.OriginNode ?? MigrationOrigin,
                byId.GetValueOrDefault(document.Id)?.Hlc ?? 0,
                OpLogKinds.DocumentUpsert,
                cursor.Collection,
                document.Id,
                SnapshotPayload(document),
                stamp))
            .ToArray();
        var applied = await ApplyEntriesAsync(Staging, cursor.TargetDb, entries, cancellationToken);
        return applied switch
        {
            Applied => cursor with
            {
                LastId = documents[^1].Id,
                Copied = cursor.Copied + documents.Count,
                Done = documents.Count < _options.BatchSize,
            },
            StepFailure f => f,
        };
    }

    private static async ValueTask<VersionsRead> ReadVersionsAsync(
        DocumentEngine engine,
        string databaseKey,
        string collection,
        IReadOnlyList<StoredDocument> documents,
        CancellationToken cancellationToken)
    {
        var read = await engine.ReadVersionedDocumentsAsync(databaseKey, collection, documents.Select(static document => document.Id).ToArray(), cancellationToken);
        return read switch
        {
            IReadOnlyList<VersionedDocument> items => (IReadOnlyList<VersionedDocument>)items,
            CollectionNotFound => (IReadOnlyList<VersionedDocument>)[],
            EngineValidationFailure invalid => new StepFailure(invalid.Message),
            StorageFailure failure => new StepFailure(failure.Detail),
        };
    }

    private static async ValueTask<string?> EnsureTargetCollectionAsync(DocumentEngine engine, CollectionDefinition legacy, CancellationToken cancellationToken)
    {
        var databaseKey = PlatformMigrationLayout.SplitStoreFor(legacy.Name);
        var created = await engine.CreateCollectionAsync(databaseKey, PlatformMigrationLayout.ToSplitDefinition(legacy), cancellationToken);
        return created switch
        {
            CollectionDefinition => null,
            CollectionAlreadyExists => null,
            EngineValidationFailure invalid => $"{databaseKey}.{legacy.Name}: {invalid.Message}",
            StorageFailure failure => $"{databaseKey}.{legacy.Name}: {failure.Detail}",
        };
    }

    private static List<CollectionDefinition> DependencyOrder(IReadOnlyList<CollectionDefinition> collections)
    {
        var byName = collections.ToDictionary(static collection => collection.Name, StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var ordered = new List<CollectionDefinition>();
        foreach (var collection in collections)
        {
            Visit(collection);
        }

        return ordered;

        void Visit(CollectionDefinition collection)
        {
            if (!visited.Add(collection.Name))
            {
                return;
            }

            var store = PlatformMigrationLayout.SplitStoreFor(collection.Name);
            foreach (var field in collection.Fields)
            {
                if (field is { Type: FieldType.Ref, RefCollection: { } target }
                    && byName.TryGetValue(target, out var dependency)
                    && string.Equals(PlatformMigrationLayout.SplitStoreFor(target), store, StringComparison.Ordinal))
                {
                    Visit(dependency);
                }
            }

            ordered.Add(collection);
        }
    }

    private static async ValueTask<MigrationCheck> SettleDeferredAsync(DocumentEngine engine, string databaseKey, CancellationToken cancellationToken)
    {
        var drained = await engine.DrainParkedOpsAsync(databaseKey, cancellationToken);
        var drainFailure = drained switch
        {
            ParkedOpsDrained => null,
            StorageFailure failure => failure.Detail,
        };
        if (drainFailure is not null)
        {
            return Fail($"deferred:{databaseKey}", drainFailure);
        }

        return await engine.ListDeferredOpsAsync(databaseKey, 20, cancellationToken) switch
        {
            IReadOnlyList<DeferredOpInfo> { Count: 0 } => Pass($"deferred:{databaseKey}", "no changes wait on missing references"),
            IReadOnlyList<DeferredOpInfo> waiting => Fail(
                $"deferred:{databaseKey}",
                $"{waiting.Count} changes wait on missing references: {string.Join(", ", waiting.Select(static op => $"{op.Collection}/{op.DocId} ({op.Reason})"))}"),
            StorageFailure failure => Fail($"deferred:{databaseKey}", failure.Detail),
        };
    }
}
