using System.Security.Cryptography;
using System.Text;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Tiering;

internal sealed record PendingPrefixPurge(
    string Id,
    string NodeId,
    string Prefix,
    string Reason,
    int Attempts,
    DateTimeOffset NextAttemptAt,
    string? LastError);

internal readonly record struct PurgeChangeSaved(string Id);

internal readonly union PurgeWriteOutcome(PurgeChangeSaved, TierStorageFailure);

internal readonly union DuePurgesOutcome(IReadOnlyList<PendingPrefixPurge>, TierStorageFailure);

internal readonly union PendingPurgeCountOutcome(long, TierStorageFailure);

public sealed class PrefixPurgeStore(DocumentEngine engine, TimeProvider timeProvider)
{
    private const string PurgeKind = "purge_prefix";
    internal const string Collection = "pending_s3_purges";

    internal const int MaxBatch = 100;

    private static readonly TimeSpan MaxBackoff = TimeSpan.FromHours(1);

    private int _initialized;

    internal async ValueTask<TierStateWriteOutcome> InitializeAsync(CancellationToken cancellationToken)
    {
        var created = await engine.CreateCollectionAsync(SystemStore.SystemDb, Definition(), cancellationToken);
        var outcome = created switch
        {
            CollectionDefinition => (TierStateWriteOutcome)new TierStateSaved(Collection),
            CollectionAlreadyExists => new TierStateSaved(Collection),
            EngineValidationFailure v => new TierStorageFailure($"Invalid {Collection} schema: {v.Message}"),
            StorageFailure s => new TierStorageFailure(s.Detail),
        };
        if (outcome is TierStateSaved)
        {
            Volatile.Write(ref _initialized, 1);
        }

        return outcome;
    }

    internal bool IsReady => Volatile.Read(ref _initialized) == 1;

    private static string PurgeId(string nodeId, string prefix) =>
        $"q_{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{nodeId}\n{PurgeKind}\n{prefix}")))[..40]}";

    internal ValueTask<PurgeWriteOutcome> SchedulePrefixPurgeAsync(string prefix, string reason, CancellationToken cancellationToken) =>
        WriteAsync(
            new PendingPrefixPurge(
                PurgeId(engine.NodeId, prefix),
                engine.NodeId,
                prefix,
                reason,
                0,
                timeProvider.GetUtcNow(),
                null),
            cancellationToken);

    internal async ValueTask<PurgeWriteOutcome> ScheduleOnceAsync(string prefix, string reason, TimeSpan delay, CancellationToken cancellationToken)
    {
        var id = PurgeId(engine.NodeId, prefix);
        var existing = await engine.GetDocumentAsync(SystemStore.SystemDb, Collection, id, cancellationToken: cancellationToken);
        return existing switch
        {
            StoredDocument => new PurgeChangeSaved(id),
            DocumentNotFound => await WriteAsync(new PendingPrefixPurge(id, engine.NodeId, prefix, reason, 0, timeProvider.GetUtcNow() + delay, null), cancellationToken),
            CollectionNotFound nf => new TierStorageFailure($"Collection '{nf.Name}' is missing."),
            EngineValidationFailure v => new TierStorageFailure(v.Message),
            StorageFailure s => new TierStorageFailure(s.Detail),
        };
    }

    internal ValueTask<PurgeWriteOutcome> ForgetAsync(string prefix, CancellationToken cancellationToken) =>
        DeleteAsync(PurgeId(engine.NodeId, prefix), cancellationToken);

    internal async ValueTask<PurgeWriteOutcome> ForgetNodeAsync(string node, CancellationToken cancellationToken)
    {
        while (true)
        {
            var page = await engine.QueryAsync(
                SystemStore.SystemDb,
                Collection,
                new QueryRequest(Where: new FilterNode(FilterOperator.Eq, "node_id", SystemDocuments.ToElement(node)), Limit: MaxBatch, IncludeTotal: false),
                cancellationToken);
            if (page is not QueryResponse { Items.Count: > 0 } found)
            {
                return page switch
                {
                    QueryResponse => new PurgeChangeSaved(node),
                    CollectionNotFound => new PurgeChangeSaved(node),
                    EngineValidationFailure v => new TierStorageFailure(v.Message),
                    StorageFailure s => new TierStorageFailure(s.Detail),
                };
            }

            foreach (var document in found.Items)
            {
                if (await DeleteAsync(document.Id, cancellationToken) is TierStorageFailure failure)
                {
                    return failure;
                }
            }
        }
    }

    internal ValueTask<PurgeWriteOutcome> ScheduleRetryAsync(PendingPrefixPurge purge, string error, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(purge);
        var attempts = purge.Attempts + 1;
        var delay = TimeSpan.FromSeconds(Math.Min(MaxBackoff.TotalSeconds, 30 * Math.Pow(2, Math.Min(attempts - 1, 10))));
        return WriteAsync(purge with { Attempts = attempts, NextAttemptAt = timeProvider.GetUtcNow() + delay, LastError = Truncate(error) }, cancellationToken);
    }

    internal ValueTask<PurgeWriteOutcome> DeleteCompletedAsync(PendingPrefixPurge purge, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(purge);
        return DeleteAsync(purge.Id, cancellationToken);
    }

    private async ValueTask<PurgeWriteOutcome> DeleteAsync(string id, CancellationToken cancellationToken)
    {
        var deleted = await engine.DeleteDocumentAsync(SystemStore.SystemDb, Collection, id, cancellationToken);
        return deleted switch
        {
            DocumentDeleted => new PurgeChangeSaved(id),
            DocumentNotFound => new PurgeChangeSaved(id),
            CollectionNotFound => new PurgeChangeSaved(id),
            ForeignKeyFailure fk => new TierStorageFailure(fk.Detail),
            StorageFailure s => new TierStorageFailure(s.Detail),
        };
    }

    internal async ValueTask<DuePurgesOutcome> ListDueBatchAsync(CancellationToken cancellationToken)
    {
        var filter = new FilterNode(
            FilterOperator.And,
            Children:
            [
                new FilterNode(FilterOperator.Eq, "node_id", SystemDocuments.ToElement(engine.NodeId)),
                new FilterNode(FilterOperator.Eq, "kind", SystemDocuments.ToElement(PurgeKind)),
            ]);
        var page = await engine.QueryAsync(
            SystemStore.SystemDb,
            Collection,
            new QueryRequest(Where: filter, Sort: [new SortSpec("next_attempt_at")], Limit: MaxBatch, IncludeTotal: false),
            cancellationToken);
        var now = timeProvider.GetUtcNow();
        return page switch
        {
            QueryResponse response => Due(response, now),
            CollectionNotFound => Array.Empty<PendingPrefixPurge>(),
            EngineValidationFailure v => new TierStorageFailure(v.Message),
            StorageFailure s => new TierStorageFailure(s.Detail),
        };
    }

    internal async ValueTask<PendingPurgeCountOutcome> CountPendingAsync(CancellationToken cancellationToken)
    {
        var page = await engine.QueryAsync(
            SystemStore.SystemDb,
            Collection,
            new QueryRequest(Where: new FilterNode(FilterOperator.Eq, "node_id", SystemDocuments.ToElement(engine.NodeId)), Limit: 1000),
            cancellationToken);
        return page switch
        {
            QueryResponse response => (long)response.Items.Count,
            CollectionNotFound => 0L,
            EngineValidationFailure => 0L,
            StorageFailure s => new TierStorageFailure(s.Detail),
        };
    }

    private async ValueTask<PurgeWriteOutcome> WriteAsync(PendingPrefixPurge purge, CancellationToken cancellationToken)
    {
        var values = new Dictionary<string, object?>
        {
            ["node_id"] = purge.NodeId,
            ["kind"] = PurgeKind,
            ["target"] = purge.Prefix,
            ["reason"] = purge.Reason,
            ["attempts"] = purge.Attempts,
            ["next_attempt_at"] = SystemDocuments.Timestamp(purge.NextAttemptAt),
        };
        if (purge.LastError is { Length: > 0 } error)
        {
            values["last_error"] = error;
        }

        var written = await engine.UpsertDocumentAsync(SystemStore.SystemDb, Collection, purge.Id, SystemDocuments.BuildJson(values), cancellationToken);
        return written switch
        {
            StoredDocument => new PurgeChangeSaved(purge.Id),
            CollectionNotFound nf => new TierStorageFailure($"Collection '{nf.Name}' is missing."),
            DocumentNotFound dnf => new TierStorageFailure($"Pending task '{dnf.Id}' vanished during write."),
            EngineValidationFailure v => new TierStorageFailure(v.Message),
            UniqueConstraintFailure u => new TierStorageFailure(u.Detail),
            ForeignKeyFailure fk => new TierStorageFailure(fk.Detail),
            StorageFailure s => new TierStorageFailure(s.Detail),
        };
    }

    private static List<PendingPrefixPurge> Due(QueryResponse response, DateTimeOffset now)
    {
        var due = new List<PendingPrefixPurge>();
        foreach (var document in response.Items)
        {
            var purge = new PendingPrefixPurge(
                document.Id,
                SystemDocuments.ReadRequiredString(document, "node_id"),
                SystemDocuments.ReadRequiredString(document, "target"),
                SystemDocuments.ReadRequiredString(document, "reason"),
                (int)SystemDocuments.ReadLong(document, "attempts"),
                SystemDocuments.ReadTimestamp(document, "next_attempt_at") ?? now,
                SystemDocuments.ReadString(document, "last_error"));
            if (purge.NextAttemptAt <= now && purge.Prefix.Length > 0)
            {
                due.Add(purge);
            }

            if (due.Count >= MaxBatch)
            {
                break;
            }
        }

        return due;
    }

    private static string Truncate(string value) => value.Length <= 512 ? value : value[..512];

    private static CreateCollectionRequest Definition() => new(
        Collection,
        CollectionMode.Schema,
        [
            new FieldDefinition("node_id", FieldType.Text, Required: true),
            new FieldDefinition("kind", FieldType.Text, Required: true, AllowedValues: [PurgeKind]),
            new FieldDefinition("target", FieldType.Text, Required: true),
            new FieldDefinition("reason", FieldType.Text),
            new FieldDefinition("attempts", FieldType.Whole),
            new FieldDefinition("next_attempt_at", FieldType.DateTime),
            new FieldDefinition("last_error", FieldType.Text),
        ]);
}
