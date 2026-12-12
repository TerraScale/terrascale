using System.Runtime.InteropServices;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Queues;

public sealed partial class QueueStore
{
    private static readonly IndexDefinition TerminalIndex = new("queue_jobs_terminal", ["terminal_ms"]);

    private sealed record Entry(
        QueueJob Job, string ProjectId, string Digest, string? ReceiptHash, JsonElement? Payload, DateTimeOffset UpdatedAt);
    private readonly record struct MissingJob;
    private readonly union EntryRead(Entry, MissingJob, QueueFailure);
    private readonly union QueueCapacity(bool, QueueFailure);

    async ValueTask<StartupOutcome> IServerInitializer.InitializeServerAsync(CancellationToken cancellationToken)
    {
        authority.EnsureValid();
        var schema = new CreateCollectionRequest(
            Collection,
            CollectionMode.Schema,
            [
                new FieldDefinition("project_id", FieldType.Ref, Required: true, RefCollection: SystemStore.ProjectsCol, OnDelete: OnDeleteAction.Cascade),
                new FieldDefinition("queue", FieldType.Text, Required: true, MinLength: 1, MaxLength: 32),
                new FieldDefinition("status", FieldType.Text, Required: true, AllowedValues: [Pending, Leased, Completed, Cancelled, Failed, Unconfirmed]),
                new FieldDefinition("due_ms", FieldType.Whole, Required: true),
                new FieldDefinition("terminal_ms", FieldType.Whole, Required: true),
                new FieldDefinition("attempts", FieldType.Whole, Required: true, Min: 0, Max: int.MaxValue),
                new FieldDefinition("digest", FieldType.Text, Required: true, MinLength: 64, MaxLength: 64),
                new FieldDefinition("receipt_hash", FieldType.Text, MinLength: 64, MaxLength: 64),
                new FieldDefinition("payload_bytes", FieldType.Whole, Required: true, Min: 0, Max: MaxSealedMailBytes),
                new FieldDefinition("payload", FieldType.Json),
            ],
            [
                new IndexDefinition("queue_jobs_due", ["project_id", "queue", "terminal_ms", "due_ms"]),
                new IndexDefinition("queue_jobs_retention", ["project_id", "terminal_ms"]),
                TerminalIndex,
            ]);
        return await engine.CreateCollectionAsync(SystemStore.SystemDb, schema, cancellationToken) switch
        {
            CollectionDefinition => new StartupReady(),
            CollectionAlreadyExists => await EnsureIndexAsync(TerminalIndex, cancellationToken),
            EngineValidationFailure error => new StartupFailed("Queues", error.Message),
            StorageFailure => new StartupFailed("Queues", "Could not initialize queue storage."),
        };
    }

    private async ValueTask<StartupOutcome> EnsureIndexAsync(IndexDefinition index, CancellationToken cancellationToken)
    {
        var existing = await engine.GetCollectionAsync(SystemStore.SystemDb, Collection, cancellationToken);
        var present = existing switch
        {
            CollectionDefinition definition => definition.Indexes.Any(candidate => string.Equals(candidate.Name, index.Name, StringComparison.Ordinal)),
            CollectionNotFound => false,
            StorageFailure => false,
        };
        if (present)
        {
            return new StartupReady();
        }

        return await engine.CreateIndexAsync(
            SystemStore.SystemDb,
            Collection,
            new CreateIndexRequest(index.Name, index.Fields, index.Unique),
            cancellationToken) switch
        {
            CollectionDefinition => new StartupReady(),
            CollectionNotFound => new StartupFailed("Queues", "Queue collection is missing."),
            EngineValidationFailure error => new StartupFailed("Queues", error.Message),
            UniqueConstraintFailure error => new StartupFailed("Queues", error.Detail),
            ForeignKeyFailure error => new StartupFailed("Queues", error.Detail),
            StorageFailure => new StartupFailed("Queues", "Could not initialize queue index."),
        };
    }

    private async ValueTask<QueueOutcome> EnqueueFreshAsync(
        string projectId, string ownerId, string queue, string id, EnqueueJobRequest request,
        string digest, DateTimeOffset now, Entry? expired, CancellationToken ct)
    {
        if (expired is not null && !await RemoveAsync(expired.Job.Id, expired.UpdatedAt, ct))
        {
            return Conflict();
        }

        return await CheckCapacityAsync(projectId, queue, now, ct) switch
        {
            bool => await ReserveAndInsertAsync(projectId, ownerId, queue, id, request, digest, ct),
            QueueFailure error => error,
        };
    }

    private async ValueTask<QueueOutcome> ReserveAndInsertAsync(
        string projectId, string ownerId, string queue, string id, EnqueueJobRequest request, string digest, CancellationToken ct)
    {
        var bytes = JsonMarshal.GetRawUtf8Value(request.Payload).Length;
        return await billing.ReserveStorageAsync(ownerId, bytes, 0, ct) switch
        {
            StorageReservation reserved => await InsertAsync(projectId, queue, id, request, digest, bytes, reserved, ct),
            PlanLimitExceeded => new QueueFailure(402, "plan_limit_exceeded", "Queue storage limit reached."),
            BillingStorageError => Storage(),
        };
    }

    private async ValueTask<QueueOutcome> InsertAsync(
        string projectId, string queue, string id, EnqueueJobRequest request, string digest, int bytes,
        StorageReservation reserved, CancellationToken ct)
    {
        using var reservation = reserved;
        var payload = Value(new
        {
            project_id = projectId,
            queue,
            status = Pending,
            due_ms = timeProvider.GetUtcNow().AddSeconds(request.DelaySeconds).ToUnixTimeMilliseconds(),
            terminal_ms = 0,
            attempts = 0,
            digest,
            payload_bytes = bytes,
            payload = request.Payload,
        });
        return await engine.InsertDocumentAsync(SystemStore.SystemDb, Collection, payload, id, ct) switch
        {
            StoredDocument document => Parse(document, projectId, queue) switch
            {
                Entry stored => stored.Job,
                MissingJob => Storage(),
                QueueFailure error => error,
            },
            UniqueConstraintFailure => Conflict(),
            ForeignKeyFailure => Missing(),
            EngineValidationFailure => Invalid("Check the job payload."),
            CollectionNotFound or DocumentNotFound or StorageFailure => Storage(),
        };
    }

    private async ValueTask<EntryRead> ReadAsync(string projectId, string queue, string id, CancellationToken ct)
    {
        if (!ValidQueue(queue) || !ValidId(projectId, id))
        {
            return new MissingJob();
        }

        return await engine.GetDocumentAsync(SystemStore.SystemDb, Collection, id, cancellationToken: ct) switch
        {
            StoredDocument found => Parse(found, projectId, queue),
            DocumentNotFound => new MissingJob(),
            CollectionNotFound or EngineValidationFailure or StorageFailure => Storage(),
        };
    }

    private async ValueTask<EntryRead> UpdateAsync(Entry entry, JsonElement patch, CancellationToken ct)
    {
        return await engine.UpdateDocumentConditionalAsync(SystemStore.SystemDb, Collection, entry.Job.Id,
            patch, partial: true, SystemDocuments.Timestamp(entry.UpdatedAt), ct) switch
        {
            StoredDocument updated => Parse(updated, entry.ProjectId, entry.Job.Queue),
            DocumentNotFound or PreconditionFailed or UniqueConstraintFailure => Conflict(),
            ForeignKeyFailure => Missing(),
            EngineValidationFailure or CollectionNotFound or StorageFailure => Storage(),
        };
    }

    private async ValueTask<bool> RemoveAsync(string id, DateTimeOffset version, CancellationToken ct) =>
        await engine.DeleteDocumentConditionalAsync(SystemStore.SystemDb, Collection, id, SystemDocuments.Timestamp(version), ct) switch
        {
            DocumentDeleted or DocumentNotFound => true,
            CollectionNotFound or PreconditionFailed or ForeignKeyFailure or EngineValidationFailure or StorageFailure => false,
        };

    private async ValueTask<QueueCapacity> CheckCapacityAsync(string projectId, string queue, DateTimeOffset now, CancellationToken ct)
    {
        var query = new QueryRequest(
            Where: new FilterNode(FilterOperator.And, Children:
            [
                Project(projectId),
                new FilterNode(FilterOperator.Gt, "terminal_ms", Value(0L)),
                new FilterNode(FilterOperator.Lte, "terminal_ms", Value((now - Retention).ToUnixTimeMilliseconds())),
            ]),
            Sort: [new SortSpec("terminal_ms")],
            Select: ["project_id"],
            Limit: EnqueuePruneBatch,
            IncludeTotal: false);

        return await engine.QueryAsync(SystemStore.SystemDb, Collection, query, ct) switch
        {
            QueryResponse response => await PruneAndCountAsync(projectId, queue, response.Items, ct),
            CollectionNotFound or EngineValidationFailure or StorageFailure => Storage(),
        };
    }

    private async ValueTask<QueueCapacity> PruneAndCountAsync(
        string projectId, string queue, IReadOnlyList<StoredDocument> expired, CancellationToken ct)
    {
        foreach (var document in expired)
        {
            if (!ValidId(projectId, document.Id) || SystemDocuments.ReadString(document, "project_id") != projectId
                || !await RemoveAsync(document.Id, document.UpdatedAt, ct))
            {
                return Storage();
            }
        }

        var isMail = string.Equals(queue, ProjectMail.Queue, StringComparison.Ordinal);
        var activeFilter = isMail
            ? new FilterNode(FilterOperator.And, Children:
            [
                Project(projectId),
                new FilterNode(FilterOperator.Eq, "queue", Value(ProjectMail.Queue)),
                new FilterNode(FilterOperator.Eq, "terminal_ms", Value(0L)),
            ])
            : new FilterNode(FilterOperator.And, Children:
            [
                Project(projectId),
                new FilterNode(FilterOperator.Eq, "terminal_ms", Value(0L)),
                new FilterNode(FilterOperator.Neq, "queue", Value(ProjectMail.Queue)),
            ]);

        var activeLimit = isMail ? MaxPendingEmailsPerProject : MaxJobsPerProject;
        var activeCheck = await engine.CountDocumentsAsync(SystemStore.SystemDb, Collection, activeFilter, ct) switch
        {
            long count when count < activeLimit => (QueueCapacity)true,
            long => new QueueFailure(429, "queue_full", isMail
                ? $"The project has reached its limit of {MaxPendingEmailsPerProject} active email jobs."
                : $"The project has reached its limit of {MaxJobsPerProject} active jobs."),
            CollectionNotFound or EngineValidationFailure or StorageFailure => Storage(),
        };
        if (activeCheck is QueueFailure)
        {
            return activeCheck;
        }

        var retainedFilter = new FilterNode(FilterOperator.And, Children:
        [
            Project(projectId),
            new FilterNode(FilterOperator.Gt, "terminal_ms", Value(0L)),
        ]);
        return await engine.CountDocumentsAsync(SystemStore.SystemDb, Collection, retainedFilter, ct) switch
        {
            long count when count < MaxRetainedTerminalJobsPerProject => true,
            long => new QueueFailure(429, "queue_full", $"The project has reached its limit of {MaxRetainedTerminalJobsPerProject} retained terminal jobs."),
            CollectionNotFound or EngineValidationFailure or StorageFailure => Storage(),
        };
    }

    private static bool ValidId(string projectId, string? id) => id is not null && id.Length == projectId.Length + 65
        && id.StartsWith(projectId, StringComparison.Ordinal) && id[projectId.Length] == '_' && ValidHash(id[^64..]);

    private static EntryRead Parse(StoredDocument document, string projectId, string queue)
    {
        if (!ValidId(projectId, document.Id) || SystemDocuments.ReadString(document, "project_id") != projectId
            || SystemDocuments.ReadString(document, "queue") != queue)
        {
            return new MissingJob();
        }

        var due = SystemDocuments.ReadLong(document, "due_ms");
        var terminal = SystemDocuments.ReadLong(document, "terminal_ms");
        var attempts = SystemDocuments.ReadLong(document, "attempts");
        var status = SystemDocuments.ReadRequiredString(document, "status");
        var receipt = SystemDocuments.ReadString(document, "receipt_hash");
        var digest = SystemDocuments.ReadRequiredString(document, "digest");
        var bytes = SystemDocuments.ReadLong(document, "payload_bytes");
        var hasPayload = document.Data.TryGetValue("payload", out var payload)
            && payload.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
        if (due < 1 || due > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()
            || terminal < 0 || terminal > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()
            || status is not (Pending or Leased or Completed or Cancelled or Failed or Unconfirmed)
            || (status is Completed or Cancelled or Failed or Unconfirmed) != (terminal > 0)
            || (status is Leased or Completed or Failed or Unconfirmed ? attempts == 0 || !ValidHash(receipt) : receipt is not null)
            || status == Unconfirmed && queue != ProjectMail.Queue
            || attempts is < 0 or > int.MaxValue || !ValidHash(digest)
            || hasPayload != (terminal == 0) || bytes is < 0 or > MaxSealedMailBytes || hasPayload != (bytes > 0))
        {
            return Storage();
        }
        var job = new QueueJob(document.Id, queue, status, DateTimeOffset.FromUnixTimeMilliseconds(due), (int)attempts,
            document.CreatedAt, terminal > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(terminal) : null);
        return new Entry(job, projectId, digest, receipt, hasPayload ? payload : null, document.UpdatedAt);
    }
}
