using System.Security.Cryptography;
using System.Text;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Tiering;

public static class PendingS3TaskKind
{
    public const string PurgePrefix = "purge_prefix";

    public const string MirrorBlob = "mirror_blob";
}

public sealed record PendingS3Task(
    string Id,
    string NodeId,
    string Kind,
    string Target,
    string Reason,
    int Attempts,
    DateTimeOffset NextAttemptAt,
    string? LastError);

public readonly record struct PendingTaskSaved(string Id);

public readonly union PendingTaskWriteOutcome(PendingTaskSaved, TierStorageFailure);

public readonly union PendingTaskListOutcome(IReadOnlyList<PendingS3Task>, TierStorageFailure);

public sealed class PendingS3TaskStore(DocumentEngine engine, TimeProvider timeProvider)
{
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

    public static string TaskId(string nodeId, string kind, string target) =>
        $"q_{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{nodeId}\n{kind}\n{target}")))[..40]}";

    public ValueTask<PendingTaskWriteOutcome> EnqueueAsync(string kind, string target, string reason, CancellationToken cancellationToken) =>
        WriteAsync(
            new PendingS3Task(
                TaskId(engine.NodeId, kind, target),
                engine.NodeId,
                kind,
                target,
                reason,
                0,
                timeProvider.GetUtcNow(),
                null),
            cancellationToken);

    public ValueTask<PendingTaskWriteOutcome> RescheduleAsync(PendingS3Task task, string error, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(task);
        var attempts = task.Attempts + 1;
        var delay = TimeSpan.FromSeconds(Math.Min(MaxBackoff.TotalSeconds, 30 * Math.Pow(2, Math.Min(attempts - 1, 10))));
        return WriteAsync(task with { Attempts = attempts, NextAttemptAt = timeProvider.GetUtcNow() + delay, LastError = Truncate(error) }, cancellationToken);
    }

    public async ValueTask<PendingTaskWriteOutcome> CompleteAsync(PendingS3Task task, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(task);
        var deleted = await engine.DeleteDocumentAsync(SystemStore.SystemDb, Collection, task.Id, cancellationToken);
        return deleted switch
        {
            DocumentDeleted => new PendingTaskSaved(task.Id),
            DocumentNotFound => new PendingTaskSaved(task.Id),
            CollectionNotFound => new PendingTaskSaved(task.Id),
            ForeignKeyFailure fk => new TierStorageFailure(fk.Detail),
            StorageFailure s => new TierStorageFailure(s.Detail),
        };
    }

    public async ValueTask<PendingTaskListOutcome> ListDueAsync(string kind, int limit, CancellationToken cancellationToken)
    {
        var filter = new FilterNode(
            FilterOperator.And,
            Children:
            [
                new FilterNode(FilterOperator.Eq, "node_id", SystemDocuments.ToElement(engine.NodeId)),
                new FilterNode(FilterOperator.Eq, "kind", SystemDocuments.ToElement(kind)),
            ]);
        var page = await engine.QueryAsync(
            SystemStore.SystemDb,
            Collection,
            new QueryRequest(Where: filter, Limit: Math.Clamp(limit, 1, MaxBatch) * 4),
            cancellationToken);
        var now = timeProvider.GetUtcNow();
        return page switch
        {
            QueryResponse response => Due(response, now, limit),
            CollectionNotFound => Array.Empty<PendingS3Task>(),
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

    private async ValueTask<PendingTaskWriteOutcome> WriteAsync(PendingS3Task task, CancellationToken cancellationToken)
    {
        var values = new Dictionary<string, object?>
        {
            ["node_id"] = task.NodeId,
            ["kind"] = task.Kind,
            ["target"] = task.Target,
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
            StoredDocument => new PendingTaskSaved(task.Id),
            CollectionNotFound nf => new TierStorageFailure($"Collection '{nf.Name}' is missing."),
            DocumentNotFound dnf => new TierStorageFailure($"Pending task '{dnf.Id}' vanished during write."),
            EngineValidationFailure v => new TierStorageFailure(v.Message),
            UniqueConstraintFailure u => new TierStorageFailure(u.Detail),
            ForeignKeyFailure fk => new TierStorageFailure(fk.Detail),
            StorageFailure s => new TierStorageFailure(s.Detail),
        };
    }

    private static List<PendingS3Task> Due(QueryResponse response, DateTimeOffset now, int limit)
    {
        var due = new List<PendingS3Task>();
        foreach (var document in response.Items)
        {
            var task = new PendingS3Task(
                document.Id,
                SystemDocuments.ReadRequiredString(document, "node_id"),
                SystemDocuments.ReadRequiredString(document, "kind"),
                SystemDocuments.ReadRequiredString(document, "target"),
                SystemDocuments.ReadRequiredString(document, "reason"),
                (int)SystemDocuments.ReadLong(document, "attempts"),
                SystemDocuments.ReadTimestamp(document, "next_attempt_at") ?? now,
                SystemDocuments.ReadString(document, "last_error"));
            if (task.NextAttemptAt <= now && task.Target.Length > 0)
            {
                due.Add(task);
            }

            if (due.Count >= limit)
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
            new FieldDefinition("kind", FieldType.Text, Required: true, AllowedValues: [PendingS3TaskKind.PurgePrefix, PendingS3TaskKind.MirrorBlob]),
            new FieldDefinition("target", FieldType.Text, Required: true),
            new FieldDefinition("reason", FieldType.Text),
            new FieldDefinition("attempts", FieldType.Whole),
            new FieldDefinition("next_attempt_at", FieldType.DateTime),
            new FieldDefinition("last_error", FieldType.Text),
        ]);
}
