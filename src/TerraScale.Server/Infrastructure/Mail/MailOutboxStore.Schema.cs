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
