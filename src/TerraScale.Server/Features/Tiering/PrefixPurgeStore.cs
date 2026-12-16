using System.Security.Cryptography;
using System.Text;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Tiering;

public sealed record PendingPrefixPurge(
    string Id,
    string NodeId,
    string Prefix,
    string Reason,
    int Attempts,
    DateTimeOffset NextAttemptAt,
    string? LastError);

public readonly record struct PurgeChangeSaved(string Id);

public readonly union PurgeWriteOutcome(PurgeChangeSaved, TierStorageFailure);

public readonly union DuePurgesOutcome(IReadOnlyList<PendingPrefixPurge>, TierStorageFailure);

public sealed class PrefixPurgeStore(DocumentEngine engine, TimeProvider timeProvider)
{
    private const string PurgeKind = "purge_prefix";
    public const string Collection = "pending_s3_purges";

    public const int MaxBatch = 100;

    private static readonly TimeSpan MaxBackoff = TimeSpan.FromHours(1);

    private int _initialized;

    public async ValueTask<TierStateWriteOutcome> InitializeAsync(CancellationToken cancellationToken)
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

    public bool IsReady => Volatile.Read(ref _initialized) == 1;

    private static string PurgeId(string nodeId, string prefix) =>
        $"q_{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{nodeId}\n{PurgeKind}\n{prefix}")))[..40]}";

    public ValueTask<PurgeWriteOutcome> SchedulePrefixPurgeAsync(string prefix, string reason, CancellationToken cancellationToken) =>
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

    public ValueTask<PurgeWriteOutcome> RescheduleAsync(PendingPrefixPurge task, string error, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(task);
        var attempts = task.Attempts + 1;
        var delay = TimeSpan.FromSeconds(Math.Min(MaxBackoff.TotalSeconds, 30 * Math.Pow(2, Math.Min(attempts - 1, 10))));
        return WriteAsync(task with { Attempts = attempts, NextAttemptAt = timeProvider.GetUtcNow() + delay, LastError = Truncate(error) }, cancellationToken);
    }

    public async ValueTask<PurgeWriteOutcome> CompleteAsync(PendingPrefixPurge task, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(task);
        var deleted = await engine.DeleteDocumentAsync(SystemStore.SystemDb, Collection, task.Id, cancellationToken);
        return deleted switch
        {
            DocumentDeleted => new PurgeChangeSaved(task.Id),
            DocumentNotFound => new PurgeChangeSaved(task.Id),
            CollectionNotFound => new PurgeChangeSaved(task.Id),
            ForeignKeyFailure fk => new TierStorageFailure(fk.Detail),
            StorageFailure s => new TierStorageFailure(s.Detail),
        };
    }

    public async ValueTask<DuePurgesOutcome> ListDueBatchAsync(CancellationToken cancellationToken)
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

    public async ValueTask<long> CountAsync(CancellationToken cancellationToken)
    {
        var page = await engine.QueryAsync(
            SystemStore.SystemDb,
            Collection,
            new QueryRequest(Where: new FilterNode(FilterOperator.Eq, "node_id", SystemDocuments.ToElement(engine.NodeId)), Limit: 1000),
            cancellationToken);
        return page switch
        {
            QueryResponse response => response.Items.Count,
            CollectionNotFound => 0,
            EngineValidationFailure => 0,
            StorageFailure => -1,
        };
    }

    private async ValueTask<PurgeWriteOutcome> WriteAsync(PendingPrefixPurge task, CancellationToken cancellationToken)
    {
        var values = new Dictionary<string, object?>
        {
            ["node_id"] = task.NodeId,
            ["kind"] = PurgeKind,
            ["target"] = task.Prefix,
            ["reason"] = task.Reason,
            ["attempts"] = task.Attempts,
            ["next_attempt_at"] = SystemDocuments.Timestamp(task.NextAttemptAt),
        };
        if (task.LastError is { Length: > 0 } error)
        {
            values["last_error"] = error;
        }

        var written = await engine.UpsertDocumentAsync(SystemStore.SystemDb, Collection, task.Id, SystemDocuments.BuildJson(values), cancellationToken);
        return written switch
        {
            StoredDocument => new PurgeChangeSaved(task.Id),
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
            var task = new PendingPrefixPurge(
                document.Id,
                SystemDocuments.ReadRequiredString(document, "node_id"),
                SystemDocuments.ReadRequiredString(document, "target"),
                SystemDocuments.ReadRequiredString(document, "reason"),
                (int)SystemDocuments.ReadLong(document, "attempts"),
                SystemDocuments.ReadTimestamp(document, "next_attempt_at") ?? now,
                SystemDocuments.ReadString(document, "last_error"));
            if (task.NextAttemptAt <= now && task.Prefix.Length > 0)
            {
                due.Add(task);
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
