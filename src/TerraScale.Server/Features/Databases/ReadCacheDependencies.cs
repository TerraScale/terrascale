using TerraScale.Engine;
using TerraScale.Engine.Live;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class ReadCacheDependencies(DocumentEngine engine, ServerConfig config, CloudflarePurgeQueue purgeQueue, TieredStorageService tiering) : IServerInitializer, IDisposable
{
    private const int MaxTagBytes = 8192;
    private readonly EventInvalidatedCache<string, Catalog> _catalogs = new(DocumentEngine.ReadMaxHotDatabases(), StringComparer.Ordinal);
    private IDisposable[] _subscriptions = [];

    public ValueTask<StartupOutcome> InitializeServerAsync(CancellationToken cancellationToken)
    {
        if (config.EdgeReadAuthEnabled || config.CloudflarePurgeEnabled)
        {
            _subscriptions =
            [
                engine.AddLocalCommitListener(OnLocalCommitted),
                engine.AddRemoteApplyListener(OnCommitted),
                engine.AddDatabaseOpenedListener(opened => _catalogs.Invalidate(opened.DatabaseKey)),
                engine.AddDatabaseDeletedListener(OnDeleted),
                engine.AddDatabaseRestoredListener(OnRestored),
            ];
        }

        return ValueTask.FromResult<StartupOutcome>(new StartupReady());
    }

    public void Dispose()
    {
        foreach (var subscription in _subscriptions)
        {
            subscription.Dispose();
        }
    }

    internal async ValueTask<string[]?> TagsAsync(
        AuthorizedDocumentRead db,
        string collection,
        CancellationToken cancellationToken,
        FilterNode? where = null,
        IReadOnlyList<IncludeSpec>? include = null,
        string? id = null)
    {
        if (!db.EdgeCacheable || db.Database.Tenant is not null)
        {
            return null;
        }

        if (!_catalogs.TryGet(db.EngineKey, out var catalog))
        {
            if (!engine.IsLocalHot(db.EngineKey))
            {
                return id is not null && include is not { Count: > 0 } && await tiering.HasIndependentDeletesAsync(db.EngineKey, cancellationToken)
                    ? DocumentTags(db.Project.Id, db.Database.Name, collection, id)
                    : null;
            }

            if (!engine.Gates.TryAcquire(db.EngineKey, out var lease))
            {
                return null;
            }

            var epoch = _catalogs.CaptureEpoch();
            lease.Dispose();
            catalog = await engine.ListCollectionsAsync(db.EngineKey, cancellationToken) switch
            {
                IReadOnlyList<CollectionDefinition> schemas => new Catalog(schemas),
                StorageFailure => null,
            };
            if (catalog is null || !_catalogs.Set(db.EngineKey, catalog, epoch))
            {
                return null;
            }
        }

        return catalog.Tags(db.Project.Id, db.Database.Name, collection, where, include, id);
    }

    private static string[] DocumentTags(string projectId, string database, string collection, string id) =>
        [ReadCacheHeaders.DatabaseTag(projectId, database), ReadCacheHeaders.AllDocumentsTag(projectId, database, collection),
            ReadCacheHeaders.DocumentTag(projectId, database, collection, id)];

    private void OnDeleted(TerraScale.Engine.DatabaseDeletedEvent deleted)
    {
        _catalogs.Invalidate(deleted.DatabaseKey);
        if (TieredStorageService.TryParseDatabaseKey(deleted.DatabaseKey, out var projectId, out var database))
        {
            purgeQueue.EnqueueDatabase(projectId, database);
        }
    }

    private void OnRestored(DatabaseRestoredEvent restored)
    {
        _catalogs.Invalidate(restored.DatabaseKey);
        if (TieredStorageService.TryParseDatabaseKey(restored.DatabaseKey, out var projectId, out var database))
        {
            purgeQueue.EnqueueDatabase(projectId, database);
        }
    }

    private void OnLocalCommitted(CommittedOpBatch batch)
    {
        if (config.CloudflarePurgeEnabled && !PlatformStorage.IsPlatformEngineKey(batch.DatabaseKey)
            && TieredStorageService.TryParseDatabaseKey(batch.DatabaseKey, out var projectId, out var database))
        {
            foreach (var entry in batch.Entries)
            {
                if (entry.Kind is OpLogKinds.DocumentInsert or OpLogKinds.DocumentUpdate or OpLogKinds.DocumentUpsert or OpLogKinds.DocumentDelete)
                {
                    purgeQueue.EnqueueDocument(projectId, database, entry.Collection, entry.DocId);
                }
            }
        }

        OnCommitted(batch);
    }

    private void OnCommitted(CommittedOpBatch batch)
    {
        if (PlatformStorage.IsPlatformEngineKey(batch.DatabaseKey))
        {
            return;
        }

        var projectId = string.Empty;
        var database = string.Empty;
        var canPurge = false;
        if (config.CloudflarePurgeEnabled
            && TieredStorageService.TryParseDatabaseKey(batch.DatabaseKey, out var parsedProject, out var parsedDatabase))
        {
            projectId = parsedProject;
            database = parsedDatabase;
            canPurge = true;
        }
        string? lastDeletePurged = null;
        string? lastInvalidatedPurged = null;
        for (var i = 0; i < batch.Entries.Count; i++)
        {
            var entry = batch.Entries[i];
            if (entry.Kind == OpLogKinds.DocumentInsert)
            {
                if (canPurge && entry.Collection is { Length: > 0 })
                {
                    purgeQueue.EnqueueCreatedDocument(projectId, database, entry.Collection);
                }

                continue;
            }

            if (entry.Kind is OpLogKinds.DocumentUpdate or OpLogKinds.DocumentUpsert)
            {
                if (canPurge && entry.Collection is { Length: > 0 })
                {
                    purgeQueue.EnqueueDocument(projectId, database, entry.Collection, entry.DocId);
                }

                continue;
            }

            if (entry.Kind == CommittedOpBatch.CollectionInvalidated)
            {
                if (canPurge && entry.Collection is { Length: > 0 } && entry.Collection != lastInvalidatedPurged)
                {
                    purgeQueue.EnqueueCollection(projectId, database, entry.Collection);
                    purgeQueue.EnqueueTag(DeleteTag(projectId, database, entry.Collection));
                    lastInvalidatedPurged = entry.Collection;
                }

                continue;
            }

            if (entry.Kind == OpLogKinds.DocumentDelete)
            {
                if (canPurge && entry.Collection is { Length: > 0 })
                {
                    purgeQueue.EnqueueDocument(projectId, database, entry.Collection, entry.DocId);
                    if (entry.Collection != lastDeletePurged)
                    {
                        purgeQueue.EnqueueTag(DeleteTag(projectId, database, entry.Collection));
                        lastDeletePurged = entry.Collection;
                    }
                }

                continue;
            }

            _catalogs.Invalidate(batch.DatabaseKey);

            if (canPurge
                && entry.Collection is { Length: > 0 }
                && entry.Kind is OpLogKinds.CollectionDrop or OpLogKinds.CollectionDropField or OpLogKinds.CollectionAddField
                && entry.Collection != lastDeletePurged)
            {
                purgeQueue.EnqueueCollection(projectId, database, entry.Collection);
                purgeQueue.EnqueueTag(DeleteTag(projectId, database, entry.Collection));
                lastDeletePurged = entry.Collection;
            }
        }
    }

    private static string DeleteTag(string projectId, string database, string collection) =>
        $"del:{ReadCacheHeaders.SanitizeTagSegment(projectId)}:{ReadCacheHeaders.SanitizeTagSegment(database)}:{ReadCacheHeaders.SanitizeTagSegment(collection)}";

    private sealed class Catalog
    {
        private readonly Dictionary<string, FieldDefinition[]> _deleteActions = new(StringComparer.Ordinal);

        private readonly Dictionary<string, CollectionDefinition> _relations = new(StringComparer.Ordinal);

        public Catalog(IReadOnlyList<CollectionDefinition> schemas)
        {
            foreach (var schema in schemas)
            {
                var actions = schema.Fields.Where(static field =>
                    field is { Type: FieldType.Ref, OnDelete: OnDeleteAction.Cascade or OnDeleteAction.SetNull }).ToArray();
                if (actions.Length > 0)
                {
                    _deleteActions.Add(schema.Name, actions);
                    _relations.Add(schema.Name, schema with
                    {
                        Fields = [.. schema.Fields.Select(static field => field.OnDelete == OnDeleteAction.Restrict
                            ? field
                            : field with { OnDelete = OnDeleteAction.Restrict })],
                    });
                }
                else
                {
                    _relations.Add(schema.Name, schema);
                }
            }
        }

        public string[]? Tags(string projectId, string database, string collection, FilterNode? where, IReadOnlyList<IncludeSpec>? include, string? id)
        {
            if (!_relations.ContainsKey(collection))
            {
                return null;
            }

            var related = include is { Count: > 0 } || UsesRelation(where);
            if (!related && !_deleteActions.ContainsKey(collection))
            {
                return id is null
                    ? [ReadCacheHeaders.DatabaseTag(projectId, database), ReadCacheHeaders.CollectionTag(projectId, database, collection)]
                    : DocumentTags(projectId, database, collection, id);
            }

            var tags = new List<string> { ReadCacheHeaders.DatabaseTag(projectId, database), ReadCacheHeaders.CollectionTag(projectId, database, collection) };
            if (id is not null)
            {
                tags.Add(ReadCacheHeaders.DocumentTag(projectId, database, collection, id));
            }

            var sources = new HashSet<string>(StringComparer.Ordinal) { collection };
            if (related)
            {
                var spec = new LiveQuerySpec(collection, Query: new QueryRequest(Where: where, Include: include));
                foreach (var source in LiveDependencyAnalyzer.AnalyzeBatch([spec], _relations).Collections)
                {
                    if (sources.Add(source))
                    {
                        tags.Add(ReadCacheHeaders.CollectionTag(projectId, database, source));
                    }
                }
            }

            var pending = new Queue<(string Collection, bool Direct)>();
            foreach (var source in sources)
            {
                pending.Enqueue((source, Direct: true));
            }

            while (pending.TryDequeue(out var next))
            {
                var (child, direct) = next;
                if (!_deleteActions.TryGetValue(child, out var actions))
                {
                    continue;
                }

                foreach (var action in actions)
                {
                    if ((direct || action.OnDelete == OnDeleteAction.Cascade)
                        && action.RefCollection is { } parent && sources.Add(parent))
                    {
                        tags.Add(DeleteTag(projectId, database, parent));
                        pending.Enqueue((parent, Direct: false));
                    }
                }
            }

            return tags.Sum(static tag => tag.Length + 1) <= MaxTagBytes ? [.. tags] : null;
        }

        private static bool UsesRelation(FilterNode? node) =>
            node?.Op == FilterOperator.Relation || node?.Children?.Any(UsesRelation) == true || node?.Args?.Any(UsesRelation) == true;

        private static bool UsesRelation(ExprNode? node) =>
            node is not null && (UsesRelation(node.Predicate) || node.Args?.Any(UsesRelation) == true);
    }
}
