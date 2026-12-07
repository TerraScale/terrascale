using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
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
    string TextBody,
    string HtmlBody,
    string? IdempotencyKey,
    int AttemptCount,
    int MaxAttempts,
    DateTimeOffset? NextAttemptAt,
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

public readonly union MailOutboxRecordOutcome(MailOutboxRecord, MailOutboxNotFound, MailOutboxStorageFailure);

public readonly union MailOutboxRecordsOutcome(IReadOnlyList<MailOutboxRecord>, MailOutboxStorageFailure);

public readonly union MailOutboxLeaseOutcome(
    MailOutboxRecord,
    MailOutboxLeaseConflict,
    MailOutboxNotFound,
    MailOutboxStorageFailure);

public readonly union MailOutboxCountsOutcome(MailOutboxCounts, MailOutboxStorageFailure);

public readonly union MailOutboxPruneOutcome(int, MailOutboxStorageFailure);

public sealed class MailOutboxStore(DocumentEngine engine, TimeProvider timeProvider) : IServerInitializer
{
    public const string CollectionName = "mail_outbox";

    public const string StatusNextIndex = "status_next";

    public const string StatusCreatedIndex = "status_created";

    public const int MaxErrorLength = 1024;

    private readonly Lock _countsGate = new();
    private MailOutboxCounts _cachedCounts;

    int IServerInitializer.Order => 10;

    public MailOutboxCounts CachedCounts
    {
        get
        {
            lock (_countsGate)
            {
                return _cachedCounts;
            }
        }
    }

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

    public async ValueTask<MailOutboxRecordOutcome> InsertAsync(
        OutgoingMail mail,
        string originNode,
        int maxAttempts,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(mail);
        var now = timeProvider.GetUtcNow();
        var id = Ulid.NewUlid(now).ToString();
        var values = new Dictionary<string, object?>
        {
            ["origin_node"] = originNode,
            ["status"] = MailOutboxStatus.Pending,
            ["priority"] = (int)mail.Priority,
            ["recipient"] = mail.To,
            ["subject"] = mail.Subject,
            ["text_body"] = mail.Text,
            ["html_body"] = mail.Html,
            ["attempt_count"] = 0,
            ["max_attempts"] = Math.Max(1, maxAttempts),
            ["next_attempt_at"] = FormatTimestamp(now),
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
            UniqueConstraintFailure u => new MailOutboxStorageFailure(u.Detail),
            ForeignKeyFailure fk => new MailOutboxStorageFailure(fk.Detail),
            StorageFailure s => new MailOutboxStorageFailure(s.Detail),
        };
    }

    public async ValueTask<MailOutboxRecordOutcome> GetAsync(string id, CancellationToken cancellationToken)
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
            StoredDocument document => ToRecord(document),
            DocumentNotFound => new MailOutboxNotFound(id),
            CollectionNotFound => new MailOutboxNotFound(id),
            EngineValidationFailure => new MailOutboxNotFound(id),
            StorageFailure s => new MailOutboxStorageFailure(s.Detail),
        };
    }

    public async ValueTask<MailOutboxRecordsOutcome> ListDueAsync(
        DateTimeOffset now,
        int limit,
        CancellationToken cancellationToken)
    {
        var filter = new FilterNode(
            FilterOperator.And,
            Children:
            [
                new FilterNode(
                    FilterOperator.In,
                    "status",
                    JsonSerializer.SerializeToElement(
                        new[] { MailOutboxStatus.Pending, MailOutboxStatus.Retrying },
                        ServerJson.Options)),
                new FilterNode(FilterOperator.Lte, "next_attempt_at", SystemDocuments.ToElement(FormatTimestamp(now))),
            ]);
        var listed = await engine.QueryAsync(
            SystemStore.SystemDb,
            CollectionName,
            new QueryRequest(
                Where: filter,
                Sort:
                [
                    new SortSpec("priority", SortDirection.Asc),
                    new SortSpec("next_attempt_at", SortDirection.Asc),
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

    public ValueTask<MailOutboxRecordOutcome> MarkSentAsync(
        string id,
        string provider,
        DateTimeOffset sentAt,
        CancellationToken cancellationToken) =>
        UpdateStatusAsync(
            id,
            new Dictionary<string, object?>
            {
                ["status"] = MailOutboxStatus.Sent,
                ["provider"] = provider,
                ["sent_at"] = FormatTimestamp(sentAt),
                ["next_attempt_at"] = null,
                ["lease_owner"] = null,
                ["lease_until"] = null,
                ["last_error"] = null,
            },
            cancellationToken);

    public ValueTask<MailOutboxRecordOutcome> MarkSentAsync(
        string id,
        int attemptCount,
        string provider,
        DateTimeOffset sentAt,
        CancellationToken cancellationToken) =>
        UpdateStatusAsync(
            id,
            new Dictionary<string, object?>
            {
                ["status"] = MailOutboxStatus.Sent,
                ["attempt_count"] = attemptCount,
                ["provider"] = provider,
                ["sent_at"] = FormatTimestamp(sentAt),
                ["next_attempt_at"] = null,
                ["lease_owner"] = null,
                ["lease_until"] = null,
                ["last_error"] = null,
            },
            cancellationToken);

    public ValueTask<MailOutboxRecordOutcome> MarkRetryAsync(
        string id,
        int attemptCount,
        DateTimeOffset nextAttemptAt,
        string error,
        CancellationToken cancellationToken) =>
        UpdateStatusAsync(
            id,
            new Dictionary<string, object?>
            {
                ["status"] = MailOutboxStatus.Retrying,
                ["attempt_count"] = attemptCount,
                ["next_attempt_at"] = FormatTimestamp(nextAttemptAt),
                ["last_error"] = TruncateError(error),
                ["lease_owner"] = null,
                ["lease_until"] = null,
            },
            cancellationToken);

    public ValueTask<MailOutboxRecordOutcome> MarkFailedAsync(
        string id,
        int attemptCount,
        string error,
        CancellationToken cancellationToken) =>
        UpdateStatusAsync(
            id,
            new Dictionary<string, object?>
            {
                ["status"] = MailOutboxStatus.Failed,
                ["attempt_count"] = attemptCount,
                ["next_attempt_at"] = null,
                ["last_error"] = TruncateError(error),
                ["lease_owner"] = null,
                ["lease_until"] = null,
            },
            cancellationToken);

    public async ValueTask<MailOutboxCountsOutcome> GetCountsAsync(CancellationToken cancellationToken)
    {
        var aggregated = await engine.AggregateAsync(
            SystemStore.SystemDb,
            CollectionName,
            new AggregateRequest(
                GroupBy: ["status"],
                Metrics: [new AggregateMetric("count", AggregateFunction.Count)]),
            cancellationToken);
        return aggregated switch
        {
            AggregateResponse response => CacheCounts(ParseCounts(response)),
            CollectionNotFound => CacheCounts(new MailOutboxCounts(0, 0, 0)),
            EngineValidationFailure v => new MailOutboxStorageFailure(v.Message),
            StorageFailure s => new MailOutboxStorageFailure(s.Detail),
        };
    }

    public async ValueTask<MailOutboxPruneOutcome> PruneExpiredAsync(
        DateTimeOffset cutoff,
        int limit,
        CancellationToken cancellationToken)
    {
        var filter = new FilterNode(
            FilterOperator.And,
            Children:
            [
                new FilterNode(
                    FilterOperator.In,
                    "status",
                    JsonSerializer.SerializeToElement(
                        new[] { MailOutboxStatus.Sent, MailOutboxStatus.Failed },
                        ServerJson.Options)),
                new FilterNode(FilterOperator.Lt, "created_at", SystemDocuments.ToElement(FormatTimestamp(cutoff))),
            ]);
        var listed = await engine.QueryAsync(
            SystemStore.SystemDb,
            CollectionName,
            new QueryRequest(Where: filter, Select: ["id"], Limit: Math.Max(1, limit), IncludeTotal: false),
            cancellationToken);
        return listed switch
        {
            QueryResponse response => await DeleteEntriesAsync(response.Items, cancellationToken),
            CollectionNotFound => 0,
            EngineValidationFailure v => new MailOutboxStorageFailure(v.Message),
            StorageFailure s => new MailOutboxStorageFailure(s.Detail),
        };
    }

    public static string FormatTimestamp(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);

    private async ValueTask<MailOutboxLeaseOutcome> ClaimWithPreconditionAsync(
        StoredDocument current,
        string nodeId,
        DateTimeOffset leaseUntil,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var record = ToRecord(current);
        if (!MailOutboxStatus.IsOpen(record.Status)
            || (record.NextAttemptAt is { } next && next > now)
            || (record.LeaseOwner is { Length: > 0 } owner
                && !string.Equals(owner, nodeId, StringComparison.Ordinal)
                && record.LeaseUntil is { } currentLease
                && currentLease > now))
        {
            return new MailOutboxLeaseConflict(current.Id);
        }

        var values = new Dictionary<string, object?>
        {
            ["lease_owner"] = nodeId,
            ["lease_until"] = FormatTimestamp(leaseUntil),
        };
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

    private async ValueTask<MailOutboxRecordOutcome> UpdateStatusAsync(
        string id,
        Dictionary<string, object?> values,
        CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(id))
        {
            return new MailOutboxNotFound(id ?? string.Empty);
        }

        var updated = await engine.UpdateDocumentAsync(
            SystemStore.SystemDb,
            CollectionName,
            id,
            SystemDocuments.BuildJson(values),
            partial: true,
            cancellationToken: cancellationToken);
        return updated switch
        {
            StoredDocument document => await OnUpdatedAsync(document, cancellationToken),
            DocumentNotFound => new MailOutboxNotFound(id),
            CollectionNotFound => new MailOutboxNotFound(id),
            EngineValidationFailure v => new MailOutboxStorageFailure(v.Message),
            UniqueConstraintFailure u => new MailOutboxStorageFailure(u.Detail),
            ForeignKeyFailure fk => new MailOutboxStorageFailure(fk.Detail),
            StorageFailure s => new MailOutboxStorageFailure(s.Detail),
        };
    }

    private async ValueTask<MailOutboxRecord> OnUpdatedAsync(StoredDocument document, CancellationToken cancellationToken)
    {
        await RefreshCountsQuietlyAsync(cancellationToken);
        return ToRecord(document);
    }

    private async ValueTask<MailOutboxPruneOutcome> DeleteEntriesAsync(
        IReadOnlyList<StoredDocument> documents,
        CancellationToken cancellationToken)
    {
        var deleted = 0;
        foreach (var document in documents)
        {
            var removed = await engine.DeleteDocumentAsync(
                SystemStore.SystemDb,
                CollectionName,
                document.Id,
                cancellationToken);
            MailOutboxStorageFailure? failure = removed switch
            {
                DocumentDeleted => null,
                DocumentNotFound => null,
                CollectionNotFound => null,
                ForeignKeyFailure fk => new MailOutboxStorageFailure(fk.Detail),
                StorageFailure s => new MailOutboxStorageFailure(s.Detail),
            };
            if (failure is { } failed)
            {
                if (deleted > 0)
                {
                    await RefreshCountsQuietlyAsync(cancellationToken);
                }

                return failed;
            }

            deleted += removed switch
            {
                DocumentDeleted => 1,
                DocumentNotFound => 0,
                CollectionNotFound => 0,
                ForeignKeyFailure => 0,
                StorageFailure => 0,
            };
        }

        if (deleted > 0)
        {
            await RefreshCountsQuietlyAsync(cancellationToken);
        }

        return deleted;
    }

    private MailOutboxRecord OnInserted(StoredDocument document)
    {
        lock (_countsGate)
        {
            _cachedCounts = _cachedCounts with { Pending = _cachedCounts.Pending + 1 };
        }

        return ToRecord(document);
    }

    private MailOutboxCounts CacheCounts(MailOutboxCounts counts)
    {
        lock (_countsGate)
        {
            _cachedCounts = counts;
        }

        return counts;
    }

    private async ValueTask RefreshCountsQuietlyAsync(CancellationToken cancellationToken)
    {
        _ = await GetCountsAsync(cancellationToken);
    }

    private async ValueTask<MailOutboxStorageFailure?> EnsureCollectionAsync(
        CreateCollectionRequest request,
        CancellationToken cancellationToken)
    {
        var created = await engine.CreateCollectionAsync(SystemStore.SystemDb, request, cancellationToken);
        return created switch
        {
            CollectionDefinition => null,
            CollectionAlreadyExists => null,
            EngineValidationFailure v => new MailOutboxStorageFailure($"Invalid {request.Name} schema: {v.Message}"),
            StorageFailure s => new MailOutboxStorageFailure(s.Detail),
        };
    }

    private async ValueTask<MailOutboxStorageFailure?> EnsureFieldsAsync(
        CreateCollectionRequest request,
        CancellationToken cancellationToken)
    {
        var existing = await engine.GetCollectionAsync(SystemStore.SystemDb, request.Name, cancellationToken);
        return existing switch
        {
            CollectionDefinition definition => await EnsureMissingFieldsAsync(request, definition, cancellationToken),
            CollectionNotFound => null,
            StorageFailure s => new MailOutboxStorageFailure(s.Detail),
        };
    }

    private async ValueTask<MailOutboxStorageFailure?> EnsureMissingFieldsAsync(
        CreateCollectionRequest request,
        CollectionDefinition definition,
        CancellationToken cancellationToken)
    {
        foreach (var field in request.Fields ?? [])
        {
            if (definition.Fields.Any(candidate => string.Equals(candidate.Name, field.Name, StringComparison.Ordinal)))
            {
                continue;
            }

            var added = await engine.AddFieldAsync(
                SystemStore.SystemDb,
                request.Name,
                field with { Required = false },
                cancellationToken);
            MailOutboxStorageFailure? failure = added switch
            {
                CollectionDefinition => null,
                CollectionNotFound nf => new MailOutboxStorageFailure($"Collection '{nf.Name}' is missing."),
                EngineValidationFailure v => new MailOutboxStorageFailure($"Adding {request.Name}.{field.Name} failed: {v.Message}"),
                UniqueConstraintFailure u => new MailOutboxStorageFailure(u.Detail),
                ForeignKeyFailure fk => new MailOutboxStorageFailure(fk.Detail),
                StorageFailure s => new MailOutboxStorageFailure(s.Detail),
            };
            if (failure is not null)
            {
                return failure;
            }
        }

        return null;
    }

    private async ValueTask<MailOutboxStorageFailure?> EnsureIndexAsync(
        IndexDefinition index,
        CancellationToken cancellationToken)
    {
        var existing = await engine.GetCollectionAsync(SystemStore.SystemDb, CollectionName, cancellationToken);
        var present = existing switch
        {
            CollectionDefinition definition => definition.Indexes.Any(candidate => string.Equals(candidate.Name, index.Name, StringComparison.Ordinal)),
            CollectionNotFound => false,
            StorageFailure => false,
        };
        if (present)
        {
            return null;
        }

        var created = await engine.CreateIndexAsync(
            SystemStore.SystemDb,
            CollectionName,
            new CreateIndexRequest(index.Name, index.Fields, index.Unique),
            cancellationToken);
        return created switch
        {
            CollectionDefinition => null,
            CollectionNotFound nf => new MailOutboxStorageFailure($"Collection '{nf.Name}' is missing."),
            EngineValidationFailure v => new MailOutboxStorageFailure($"Invalid {index.Name} index: {v.Message}"),
            UniqueConstraintFailure u => new MailOutboxStorageFailure(u.Detail),
            ForeignKeyFailure fk => new MailOutboxStorageFailure(fk.Detail),
            StorageFailure s => new MailOutboxStorageFailure(s.Detail),
        };
    }

    private static CreateCollectionRequest OutboxDefinition() => new(
        CollectionName,
        CollectionMode.Schema,
        [
            new FieldDefinition("origin_node", FieldType.Text, Required: true),
            new FieldDefinition(
                "status",
                FieldType.Text,
                Required: true,
                AllowedValues:
                [
                    MailOutboxStatus.Pending,
                    MailOutboxStatus.Retrying,
                    MailOutboxStatus.Sent,
                    MailOutboxStatus.Failed,
                ]),
            new FieldDefinition("priority", FieldType.Whole, Required: true),
            new FieldDefinition("recipient", FieldType.Text, Required: true),
            new FieldDefinition("subject", FieldType.Text, Required: true),
            new FieldDefinition("text_body", FieldType.Text, Required: true),
            new FieldDefinition("html_body", FieldType.Text, Required: true),
            new FieldDefinition("idempotency_key", FieldType.Text),
            new FieldDefinition("attempt_count", FieldType.Whole, Required: true),
            new FieldDefinition("max_attempts", FieldType.Whole, Required: true),
            new FieldDefinition("next_attempt_at", FieldType.DateTime),
            new FieldDefinition("lease_owner", FieldType.Text),
            new FieldDefinition("lease_until", FieldType.DateTime),
            new FieldDefinition("provider", FieldType.Text),
            new FieldDefinition("last_error", FieldType.Text),
            new FieldDefinition("created_at", FieldType.DateTime, Required: true),
            new FieldDefinition("sent_at", FieldType.DateTime),
        ],
        [
            new IndexDefinition(StatusNextIndex, ["status", "next_attempt_at"]),
            new IndexDefinition(StatusCreatedIndex, ["status", "created_at"]),
        ]);

    private static MailOutboxCounts ParseCounts(AggregateResponse response)
    {
        var pending = 0;
        var retrying = 0;
        var failed = 0;
        foreach (var row in response.Rows)
        {
            if (!row.TryGetValue("status", out var statusElement)
                || statusElement.ValueKind != JsonValueKind.String
                || statusElement.GetString() is not { Length: > 0 } status
                || !row.TryGetValue("count", out var countElement)
                || countElement.ValueKind != JsonValueKind.Number
                || !countElement.TryGetInt64(out var rawCount))
            {
                continue;
            }

            var count = (int)Math.Clamp(rawCount, 0L, int.MaxValue);
            if (string.Equals(status, MailOutboxStatus.Pending, StringComparison.Ordinal))
            {
                pending = count;
            }
            else if (string.Equals(status, MailOutboxStatus.Retrying, StringComparison.Ordinal))
            {
                retrying = count;
            }
            else if (string.Equals(status, MailOutboxStatus.Failed, StringComparison.Ordinal))
            {
                failed = count;
            }
        }

        return new MailOutboxCounts(pending, retrying, failed);
    }

    private static MailOutboxRecord ToRecord(StoredDocument document) => new(
        document.Id,
        SystemDocuments.ReadRequiredString(document, "origin_node"),
        SystemDocuments.ReadRequiredString(document, "status"),
        (MailPriority)Math.Clamp((int)SystemDocuments.ReadLong(document, "priority"), (int)MailPriority.High, (int)MailPriority.Bulk),
        SystemDocuments.ReadRequiredString(document, "recipient"),
        SystemDocuments.ReadRequiredString(document, "subject"),
        SystemDocuments.ReadRequiredString(document, "text_body"),
        SystemDocuments.ReadRequiredString(document, "html_body"),
        SystemDocuments.ReadString(document, "idempotency_key"),
        (int)SystemDocuments.ReadLong(document, "attempt_count"),
        (int)SystemDocuments.ReadLong(document, "max_attempts"),
        SystemDocuments.ReadTimestamp(document, "next_attempt_at"),
        SystemDocuments.ReadString(document, "lease_owner"),
        SystemDocuments.ReadTimestamp(document, "lease_until"),
        SystemDocuments.ReadString(document, "provider"),
        SystemDocuments.ReadString(document, "last_error"),
        SystemDocuments.ReadTimestamp(document, "created_at") ?? document.CreatedAt,
        SystemDocuments.ReadTimestamp(document, "sent_at"),
        document.UpdatedAt);

    private static string TruncateError(string value) =>
        string.IsNullOrEmpty(value)
            ? string.Empty
            : value.Length <= MaxErrorLength ? value : value[..MaxErrorLength];
}
