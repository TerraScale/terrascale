using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Tiering;

namespace TerraScale.Server.Infrastructure.Mail;

public sealed partial class MailOutboxStore
{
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

        if (index.Unique && string.Equals(index.Name, IdempotencyKeyIndex, StringComparison.Ordinal))
        {
            if (await DeduplicateIdempotencyKeysAsync(cancellationToken) is { } dedupeFailure)
            {
                return dedupeFailure;
            }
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

    private readonly record struct IdempotencyWinner(
        string Id,
        bool Sent,
        DateTimeOffset? SentAt,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt);

    private async ValueTask<MailOutboxStorageFailure?> DeduplicateIdempotencyKeysAsync(CancellationToken cancellationToken)
    {
        const int PageSize = 500;
        var nonNullKey = new FilterNode(
            FilterOperator.IsNull,
            "idempotency_key",
            JsonSerializer.SerializeToElement(false, ServerJson.Options));
        var winners = new Dictionary<string, IdempotencyWinner>(StringComparer.Ordinal);
        string? cursor = null;
        while (true)
        {
            var filter = cursor is null
                ? nonNullKey
                : new FilterNode(
                    FilterOperator.And,
                    Children:
                    [
                        nonNullKey,
                        new FilterNode(FilterOperator.Gt, "id", SystemDocuments.ToElement(cursor)),
                    ]);
            var listed = await engine.QueryAsync(
                SystemStore.SystemDb,
                CollectionName,
                new QueryRequest(
                    Where: filter,
                    Sort: [new SortSpec("id", SortDirection.Asc)],
                    Select: ["id", "status", "idempotency_key", "created_at", "sent_at"],
                    Limit: PageSize,
                    IncludeTotal: false),
                cancellationToken);
            if (listed is not QueryResponse response)
            {
                return listed switch
                {
                    CollectionNotFound => null,
                    EngineValidationFailure v => new MailOutboxStorageFailure(v.Message),
                    StorageFailure s => new MailOutboxStorageFailure(s.Detail),
                    QueryResponse => null,
                };
            }

            foreach (var item in response.Items)
            {
                var key = SystemDocuments.ReadString(item, "idempotency_key");
                if (string.IsNullOrEmpty(key))
                {
                    if (await ClearIdempotencyKeyAsync(item.Id, cancellationToken) is { } clearEmptyFailure)
                    {
                        return clearEmptyFailure;
                    }

                    continue;
                }

                var candidate = new IdempotencyWinner(
                    item.Id,
                    string.Equals(SystemDocuments.ReadString(item, "status"), MailOutboxStatus.Sent, StringComparison.Ordinal),
                    SystemDocuments.ReadTimestamp(item, "sent_at"),
                    SystemDocuments.ReadTimestamp(item, "created_at") ?? item.CreatedAt,
                    item.UpdatedAt);
                if (!winners.TryGetValue(key, out var existing))
                {
                    winners[key] = candidate;
                    continue;
                }

                if (IsPreferredIdempotencyWinner(candidate, existing))
                {
                    if (await ClearIdempotencyKeyAsync(existing.Id, cancellationToken) is { } clearExistingFailure)
                    {
                        return clearExistingFailure;
                    }

                    winners[key] = candidate;
                }
                else if (await ClearIdempotencyKeyAsync(candidate.Id, cancellationToken) is { } clearCandidateFailure)
                {
                    return clearCandidateFailure;
                }
            }

            if (response.Items.Count < PageSize)
            {
                return null;
            }

            cursor = response.Items[^1].Id;
        }
    }

    private static bool IsPreferredIdempotencyWinner(IdempotencyWinner candidate, IdempotencyWinner existing)
    {
        if (candidate.Sent != existing.Sent)
        {
            return candidate.Sent;
        }

        if (candidate.Sent && candidate.SentAt != existing.SentAt)
        {
            return (candidate.SentAt ?? DateTimeOffset.MinValue) > (existing.SentAt ?? DateTimeOffset.MinValue);
        }

        if (candidate.CreatedAt != existing.CreatedAt)
        {
            return candidate.CreatedAt > existing.CreatedAt;
        }

        if (candidate.UpdatedAt != existing.UpdatedAt)
        {
            return candidate.UpdatedAt > existing.UpdatedAt;
        }

        return string.CompareOrdinal(candidate.Id, existing.Id) > 0;
    }

    private async ValueTask<MailOutboxStorageFailure?> ClearIdempotencyKeyAsync(
        string id,
        CancellationToken cancellationToken)
    {
        var updated = await engine.UpdateDocumentAsync(
            SystemStore.SystemDb,
            CollectionName,
            id,
            SystemDocuments.BuildJson(new Dictionary<string, object?> { ["idempotency_key"] = null }),
            partial: true,
            cancellationToken: cancellationToken);
        return updated switch
        {
            StoredDocument => null,
            DocumentNotFound => null,
            CollectionNotFound => null,
            EngineValidationFailure v => new MailOutboxStorageFailure(v.Message),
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
            new FieldDefinition("sealed_body", FieldType.Text),
            new FieldDefinition("seal_key", FieldType.Text),
            new FieldDefinition("idempotency_key", FieldType.Text),
            new FieldDefinition("attempt_count", FieldType.Whole, Required: true),
            new FieldDefinition("max_attempts", FieldType.Whole, Required: true),
            new FieldDefinition("next_attempt_at", FieldType.DateTime),
            new FieldDefinition("due_at", FieldType.DateTime),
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
            new IndexDefinition(StatusDueIndex, ["status", "due_at"]),
            new IndexDefinition(IdempotencyKeyIndex, ["idempotency_key"], Unique: true),
        ]);

    private static MailOutboxRecord ToRecord(StoredDocument document)
    {
        var sealKey = SystemDocuments.ReadString(document, "seal_key");
        MailOutboxBody body = sealKey is { Length: > 0 }
            ? new SealedMailBody(sealKey, SystemDocuments.ReadRequiredString(document, "sealed_body"))
            : new LegacyMailBody(
                SystemDocuments.ReadRequiredString(document, "text_body"),
                SystemDocuments.ReadRequiredString(document, "html_body"));
        return new MailOutboxRecord(
            document.Id,
            SystemDocuments.ReadRequiredString(document, "origin_node"),
            SystemDocuments.ReadRequiredString(document, "status"),
            (MailPriority)Math.Clamp((int)SystemDocuments.ReadLong(document, "priority"), (int)MailPriority.High, (int)MailPriority.Bulk),
            SystemDocuments.ReadRequiredString(document, "recipient"),
            SystemDocuments.ReadRequiredString(document, "subject"),
            body,
            SystemDocuments.ReadString(document, "idempotency_key"),
            (int)SystemDocuments.ReadLong(document, "attempt_count"),
            (int)SystemDocuments.ReadLong(document, "max_attempts"),
            SystemDocuments.ReadTimestamp(document, sealKey is { Length: > 0 } ? "due_at" : "next_attempt_at"),
            SystemDocuments.ReadString(document, "lease_owner"),
            SystemDocuments.ReadTimestamp(document, "lease_until"),
            SystemDocuments.ReadString(document, "provider"),
            SystemDocuments.ReadString(document, "last_error"),
            SystemDocuments.ReadTimestamp(document, "created_at") ?? document.CreatedAt,
            SystemDocuments.ReadTimestamp(document, "sent_at"),
            document.UpdatedAt);
    }
}
