using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Tiering;

namespace TerraScale.Server.Infrastructure.Mail;

public static class MailOutboxStatus
{
    public const string Pending = "pending";

    public const string Retrying = "retrying";

    public const string Sent = "sent";

    public const string Failed = "failed";

    public static bool IsOpen(string status) =>
        string.Equals(status, Pending, StringComparison.Ordinal)
        || string.Equals(status, Retrying, StringComparison.Ordinal);
}

public sealed record MailOutboxRecord(
    string Id,
    string OriginNode,
    string Status,
    MailPriority Priority,
    string Recipient,
    string Subject,
    MailOutboxBody Body,
    string? IdempotencyKey,
    int AttemptCount,
    int MaxAttempts,
    DateTimeOffset? DueAt,
    string? LeaseOwner,
    DateTimeOffset? LeaseUntil,
    string? Provider,
    string? LastError,
    DateTimeOffset CreatedAt,
    DateTimeOffset? SentAt,
    DateTimeOffset UpdatedAt);

public readonly record struct MailOutboxCounts(int Pending, int Retrying, int Failed);

public readonly record struct MailOutboxStoreReady;

public readonly record struct MailOutboxNotFound(string Id);

public readonly record struct MailOutboxLeaseConflict(string Id);

public readonly record struct MailOutboxStorageFailure(string Message);

public readonly union MailOutboxInitOutcome(MailOutboxStoreReady, MailOutboxStorageFailure);

public readonly union MailOutboxInsertOutcome(MailOutboxRecord, MailOutboxStorageFailure);

public readonly union MailOutboxRecordsOutcome(IReadOnlyList<MailOutboxRecord>, MailOutboxStorageFailure);

public readonly union MailOutboxLeaseOutcome(
    MailOutboxRecord,
    MailOutboxLeaseConflict,
    MailOutboxNotFound,
    MailOutboxStorageFailure);

public readonly union MailOutboxCountsOutcome(MailOutboxCounts, MailOutboxStorageFailure);

public readonly union MailOutboxPruneOutcome(int, MailOutboxStorageFailure);

public sealed partial class MailOutboxStore(DocumentEngine engine, TimeProvider timeProvider, ServerConfig config) : IServerInitializer
{
    public const string CollectionName = "mail_outbox";

    public const string StatusNextIndex = "status_next";

    public const string StatusCreatedIndex = "status_created";

    public const string StatusDueIndex = "status_due";

    public const string IdempotencyKeyIndex = "idempotency_key";

    public const int MaxErrorLength = 1024;

    private static readonly string[] OpenStatuses = [MailOutboxStatus.Pending, MailOutboxStatus.Retrying];

    private readonly MailSeal _seal = new(config.MasterKey);

    int IServerInitializer.Order => 10;

    public string SealKeyId => _seal.KeyId;

    async ValueTask<StartupOutcome> IServerInitializer.InitializeServerAsync(CancellationToken cancellationToken) =>
        await InitializeAsync(cancellationToken) switch
        {
            MailOutboxStoreReady => new StartupReady(),
            MailOutboxStorageFailure failure => new StartupFailed("MailOutbox", failure.Message),
        };

    public async ValueTask<MailOutboxInitOutcome> InitializeAsync(CancellationToken cancellationToken)
    {
        var definition = OutboxDefinition();
        var collectionFailure = await EnsureCollectionAsync(definition, cancellationToken)
            ?? await EnsureFieldsAsync(definition, cancellationToken);
        if (collectionFailure is { } failure)
        {
            return failure;
        }

        foreach (var index in definition.Indexes ?? [])
        {
            if (await EnsureIndexAsync(index, cancellationToken) is { } indexFailure)
            {
                return indexFailure;
            }
        }

        var counts = await GetCountsAsync(cancellationToken);
        return counts switch
        {
            MailOutboxCounts => new MailOutboxStoreReady(),
            MailOutboxStorageFailure countsFailure => countsFailure,
        };
    }

    public MailOpenOutcome Open(MailOutboxRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return record.Body switch
        {
            SealedMailBody sealedBody => _seal.Open(record.Id, sealedBody),
            LegacyMailBody legacy => new OpenedMailBody(legacy.Text, legacy.Html),
        };
    }

    public async ValueTask<MailOutboxInsertOutcome> InsertAsync(
        OutgoingMail mail,
        string originNode,
        int maxAttempts,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(mail);
        var now = timeProvider.GetUtcNow();
        var id = !string.IsNullOrEmpty(mail.IdempotencyKey)
            ? IdempotentRecordId(mail.IdempotencyKey)
            : Ulid.NewUlid(now).ToString();
        var body = _seal.Seal(id, mail.Text, mail.Html, mail.ExpiresAt);
        var values = new Dictionary<string, object?>
        {
            ["origin_node"] = originNode,
            ["status"] = MailOutboxStatus.Pending,
            ["priority"] = (int)mail.Priority,
            ["recipient"] = mail.To,
            ["subject"] = mail.Subject,
            ["text_body"] = string.Empty,
            ["html_body"] = string.Empty,
            ["sealed_body"] = body.Envelope,
            ["seal_key"] = body.KeyId,
            ["due_at"] = FormatTimestamp(now),
            ["attempt_count"] = 0,
            ["max_attempts"] = Math.Max(1, maxAttempts),
            ["created_at"] = FormatTimestamp(now),
        };
        if (!string.IsNullOrEmpty(mail.IdempotencyKey))
        {
            values["idempotency_key"] = mail.IdempotencyKey;
        }

        var inserted = await engine.InsertDocumentAsync(
            SystemStore.SystemDb,
            CollectionName,
            SystemDocuments.BuildJson(values),
            id,
            cancellationToken);
        return inserted switch
        {
            StoredDocument document => OnInserted(document),
            CollectionNotFound nf => new MailOutboxStorageFailure($"Collection '{nf.Name}' is missing; call InitializeAsync first."),
            DocumentNotFound dnf => new MailOutboxStorageFailure($"Mail outbox entry '{dnf.Id}' vanished during insert."),
            EngineValidationFailure v => new MailOutboxStorageFailure(v.Message),
            UniqueConstraintFailure u when !string.IsNullOrEmpty(mail.IdempotencyKey) =>
                await FindExistingIdempotentAsync(id, mail.IdempotencyKey, u.Detail, cancellationToken),
            UniqueConstraintFailure u => new MailOutboxStorageFailure(u.Detail),
            ForeignKeyFailure fk => new MailOutboxStorageFailure(fk.Detail),
            StorageFailure s => new MailOutboxStorageFailure(s.Detail),
        };
    }

    public static string IdempotentRecordId(string idempotencyKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(idempotencyKey);
        return "mail_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(idempotencyKey)))[..48];
    }

    private async ValueTask<MailOutboxInsertOutcome> FindExistingIdempotentAsync(
        string id,
        string idempotencyKey,
        string conflictDetail,
        CancellationToken cancellationToken)
    {
        var found = await engine.GetDocumentAsync(
            SystemStore.SystemDb,
            CollectionName,
            id,
            cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument existing => ToRecord(existing),
            DocumentNotFound => await QueryByIdempotencyKeyAsync(idempotencyKey, conflictDetail, cancellationToken),
            CollectionNotFound nf => new MailOutboxStorageFailure($"Collection '{nf.Name}' is missing; call InitializeAsync first."),
            EngineValidationFailure v => new MailOutboxStorageFailure(v.Message),
            StorageFailure s => new MailOutboxStorageFailure(s.Detail),
        };
    }

    private async ValueTask<MailOutboxInsertOutcome> QueryByIdempotencyKeyAsync(
        string idempotencyKey,
        string conflictDetail,
        CancellationToken cancellationToken)
    {
        var listed = await engine.QueryAsync(
            SystemStore.SystemDb,
            CollectionName,
            new QueryRequest(
                Where: new FilterNode(FilterOperator.Eq, "idempotency_key", SystemDocuments.ToElement(idempotencyKey)),
                Limit: 1,
                IncludeTotal: false),
            cancellationToken);
        return listed switch
        {
            QueryResponse { Items: [var existing] } => ToRecord(existing),
            QueryResponse => new MailOutboxStorageFailure(conflictDetail),
            CollectionNotFound nf => new MailOutboxStorageFailure($"Collection '{nf.Name}' is missing; call InitializeAsync first."),
            EngineValidationFailure v => new MailOutboxStorageFailure(v.Message),
            StorageFailure s => new MailOutboxStorageFailure(s.Detail),
        };
    }

    public async ValueTask<MailOutboxRecordsOutcome> ListDueAsync(
        DateTimeOffset now,
        string selfNode,
        DateTimeOffset takeoverBefore,
        int limit,
        CancellationToken cancellationToken)
    {
        var self = SystemDocuments.ToElement(selfNode);
        var sealKey = new FilterNode(FilterOperator.Eq, "seal_key", SystemDocuments.ToElement(_seal.KeyId));
        var available = new FilterNode(FilterOperator.Or, Children:
        [
            new FilterNode(FilterOperator.IsNull, "lease_until"),
            new FilterNode(FilterOperator.Lte, "lease_until", SystemDocuments.ToElement(FormatTimestamp(now))),
        ]);
        var own = await QueryOpenAsync(
            [
                new FilterNode(FilterOperator.Eq, "origin_node", self),
                new FilterNode(FilterOperator.Lte, "due_at", SystemDocuments.ToElement(FormatTimestamp(now))),
                sealKey,
                available,
            ],
            "due_at",
            limit,
            cancellationToken);
        if (own is not IReadOnlyList<MailOutboxRecord> ownRecords)
        {
            return own;
        }

        var foreign = await QueryOpenAsync(
            [
                new FilterNode(FilterOperator.Neq, "origin_node", self),
                new FilterNode(FilterOperator.Lte, "due_at", SystemDocuments.ToElement(FormatTimestamp(takeoverBefore))),
                sealKey,
                available,
            ],
            "due_at",
            limit,
            cancellationToken);
        if (foreign is not IReadOnlyList<MailOutboxRecord> foreignRecords)
        {
            return foreign;
        }

        var legacy = await QueryOpenAsync(
            [
                available,
                new FilterNode(FilterOperator.Lte, "next_attempt_at", SystemDocuments.ToElement(FormatTimestamp(now))),
                new FilterNode(
                    FilterOperator.Or,
                    Children:
                    [
                        new FilterNode(FilterOperator.Eq, "origin_node", self),
                        new FilterNode(FilterOperator.Lte, "next_attempt_at", SystemDocuments.ToElement(FormatTimestamp(takeoverBefore))),
                    ]),
            ],
            "next_attempt_at",
            limit,
            cancellationToken);
        return legacy switch
        {
            IReadOnlyList<MailOutboxRecord> legacyRecords => ownRecords.Concat(foreignRecords).Concat(legacyRecords).ToArray(),
            MailOutboxStorageFailure failure => failure,
        };
    }

    public async ValueTask<MailOutboxLeaseOutcome> TryAcquireLeaseAsync(
        string id,
        string nodeId,
        DateTimeOffset leaseUntil,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(id))
        {
            return new MailOutboxNotFound(id ?? string.Empty);
        }

        var found = await engine.GetDocumentAsync(
            SystemStore.SystemDb,
            CollectionName,
            id,
            cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument document => await ClaimWithPreconditionAsync(document, nodeId, leaseUntil, now, cancellationToken),
            DocumentNotFound => new MailOutboxNotFound(id),
            CollectionNotFound => new MailOutboxNotFound(id),
            EngineValidationFailure => new MailOutboxNotFound(id),
            StorageFailure s => new MailOutboxStorageFailure(s.Detail),
        };
    }

    public static string FormatTimestamp(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);

    private async ValueTask<MailOutboxRecordsOutcome> QueryOpenAsync(
        FilterNode[] conditions,
        string dueField,
        int limit,
        CancellationToken cancellationToken)
    {
        var filter = new FilterNode(
            FilterOperator.And,
            Children:
            [
                new FilterNode(FilterOperator.In, "status", JsonSerializer.SerializeToElement(OpenStatuses, ServerJson.Options)),
                .. conditions,
            ]);
        var listed = await engine.QueryAsync(
            SystemStore.SystemDb,
            CollectionName,
            new QueryRequest(
                Where: filter,
                Sort:
                [
                    new SortSpec("priority", SortDirection.Asc),
                    new SortSpec(dueField, SortDirection.Asc),
                ],
                Limit: Math.Max(1, limit),
                IncludeTotal: false),
            cancellationToken);
        return listed switch
        {
            QueryResponse response => response.Items.Select(ToRecord).ToArray(),
            CollectionNotFound => Array.Empty<MailOutboxRecord>(),
            EngineValidationFailure v => new MailOutboxStorageFailure(v.Message),
            StorageFailure s => new MailOutboxStorageFailure(s.Detail),
        };
    }

    private async ValueTask<MailOutboxLeaseOutcome> ClaimWithPreconditionAsync(
        StoredDocument current,
        string nodeId,
        DateTimeOffset leaseUntil,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var record = ToRecord(current);
        if (!MailOutboxStatus.IsOpen(record.Status)
            || (record.DueAt is { } due && due > now)
            || (record.LeaseUntil is { } currentLease && currentLease > now))
        {
            return new MailOutboxLeaseConflict(current.Id);
        }

        var values = new Dictionary<string, object?>
        {
            ["lease_owner"] = nodeId,
            ["lease_until"] = FormatTimestamp(leaseUntil),
        };
        return record.Body switch
        {
            SealedMailBody => await ClaimAsync(current, values, cancellationToken),
            LegacyMailBody legacy => await ClaimAsync(
                current,
                Adopt(values, _seal.Seal(record.Id, legacy.Text, legacy.Html), nodeId, record.DueAt ?? now),
                cancellationToken),
        };
    }

    private static Dictionary<string, object?> Adopt(Dictionary<string, object?> values, SealedMailBody body, string nodeId, DateTimeOffset dueAt)
    {
        values["origin_node"] = nodeId;
        values["text_body"] = string.Empty;
        values["html_body"] = string.Empty;
        values["sealed_body"] = body.Envelope;
        values["seal_key"] = body.KeyId;
        values["due_at"] = FormatTimestamp(dueAt);
        values["next_attempt_at"] = null;
        return values;
    }

    private async ValueTask<MailOutboxLeaseOutcome> ClaimAsync(
        StoredDocument current,
        Dictionary<string, object?> values,
        CancellationToken cancellationToken)
    {
        var updated = await engine.UpdateDocumentConditionalAsync(
            SystemStore.SystemDb,
            CollectionName,
            current.Id,
            SystemDocuments.BuildJson(values),
            partial: true,
            expectedUpdatedAt: FormatTimestamp(current.UpdatedAt),
            cancellationToken: cancellationToken);
        return updated switch
        {
            StoredDocument document => ToRecord(document),
            PreconditionFailed => new MailOutboxLeaseConflict(current.Id),
            DocumentNotFound => new MailOutboxNotFound(current.Id),
            CollectionNotFound => new MailOutboxNotFound(current.Id),
            EngineValidationFailure v => new MailOutboxStorageFailure(v.Message),
            UniqueConstraintFailure u => new MailOutboxStorageFailure(u.Detail),
            ForeignKeyFailure fk => new MailOutboxStorageFailure(fk.Detail),
            StorageFailure s => new MailOutboxStorageFailure(s.Detail),
        };
    }
}
