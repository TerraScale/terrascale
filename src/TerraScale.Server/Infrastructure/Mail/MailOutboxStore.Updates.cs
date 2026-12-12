using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Tiering;

namespace TerraScale.Server.Infrastructure.Mail;

public sealed partial class MailOutboxStore
{
    private static readonly string[] ClosedStatuses = [MailOutboxStatus.Sent, MailOutboxStatus.Failed];

    public ValueTask<MailOutboxLeaseOutcome> MarkSentAsync(
        MailOutboxRecord leased,
        int attemptCount,
        string provider,
        DateTimeOffset sentAt,
        CancellationToken cancellationToken) =>
        UpdateStatusAsync(
            leased,
            new Dictionary<string, object?>
            {
                ["status"] = MailOutboxStatus.Sent,
                ["attempt_count"] = attemptCount,
                ["provider"] = provider,
                ["sent_at"] = FormatTimestamp(sentAt),
                ["due_at"] = null,
                ["next_attempt_at"] = null,
                ["lease_owner"] = null,
                ["lease_until"] = null,
                ["last_error"] = null,
                ["text_body"] = string.Empty,
                ["html_body"] = string.Empty,
                ["sealed_body"] = string.Empty,
            },
            cancellationToken);

    public ValueTask<MailOutboxLeaseOutcome> MarkRetryAsync(
        MailOutboxRecord leased,
        int attemptCount,
        DateTimeOffset nextAttemptAt,
        string error,
        CancellationToken cancellationToken) =>
        UpdateStatusAsync(
            leased,
            new Dictionary<string, object?>
            {
                ["status"] = MailOutboxStatus.Retrying,
                ["attempt_count"] = attemptCount,
                ["due_at"] = FormatTimestamp(nextAttemptAt),
                ["last_error"] = TruncateError(error),
                ["lease_owner"] = null,
                ["lease_until"] = null,
            },
            cancellationToken);

    public ValueTask<MailOutboxLeaseOutcome> MarkFailedAsync(
        MailOutboxRecord leased,
        int attemptCount,
        string error,
        CancellationToken cancellationToken) =>
        UpdateStatusAsync(
            leased,
            new Dictionary<string, object?>
            {
                ["status"] = MailOutboxStatus.Failed,
                ["attempt_count"] = attemptCount,
                ["due_at"] = null,
                ["next_attempt_at"] = null,
                ["last_error"] = TruncateError(error),
                ["lease_owner"] = null,
                ["lease_until"] = null,
                ["text_body"] = string.Empty,
                ["html_body"] = string.Empty,
                ["sealed_body"] = string.Empty,
            },
            cancellationToken);

    public ValueTask<MailOutboxPruneOutcome> PruneExpiredAsync(
        DateTimeOffset cutoff,
        int limit,
        CancellationToken cancellationToken) =>
        PruneAsync(
            new FilterNode(
                FilterOperator.And,
                Children:
                [
                    new FilterNode(FilterOperator.In, "status", JsonSerializer.SerializeToElement(ClosedStatuses, ServerJson.Options)),
                    new FilterNode(FilterOperator.Lt, "created_at", SystemDocuments.ToElement(FormatTimestamp(cutoff))),
                ]),
            limit,
            cancellationToken);

    public ValueTask<MailOutboxPruneOutcome> PruneForeignSealedAsync(
        DateTimeOffset cutoff,
        int limit,
        CancellationToken cancellationToken) =>
        PruneAsync(
            new FilterNode(
                FilterOperator.And,
                Children:
                [
                    new FilterNode(FilterOperator.In, "status", JsonSerializer.SerializeToElement(OpenStatuses, ServerJson.Options)),
                    new FilterNode(FilterOperator.Neq, "seal_key", SystemDocuments.ToElement(_seal.KeyId)),
                    new FilterNode(FilterOperator.Lt, "created_at", SystemDocuments.ToElement(FormatTimestamp(cutoff))),
                ]),
            limit,
            cancellationToken);

    private async ValueTask<MailOutboxPruneOutcome> PruneAsync(FilterNode filter, int limit, CancellationToken cancellationToken)
    {
        var listed = await engine.QueryAsync(
            SystemStore.SystemDb,
            CollectionName,
            new QueryRequest(Where: filter, Select: ["id", "status"], Limit: Math.Max(1, limit), IncludeTotal: false),
            cancellationToken);
        return listed switch
        {
            QueryResponse response => await DeleteEntriesAsync(response.Items, cancellationToken),
            CollectionNotFound => 0,
            EngineValidationFailure v => new MailOutboxStorageFailure(v.Message),
            StorageFailure s => new MailOutboxStorageFailure(s.Detail),
        };
    }

    private async ValueTask<MailOutboxLeaseOutcome> UpdateStatusAsync(
        MailOutboxRecord leased,
        Dictionary<string, object?> values,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(leased);
        if (!Identifiers.IsValidDocumentId(leased.Id))
        {
            return new MailOutboxNotFound(leased.Id ?? string.Empty);
        }

        var patch = SystemDocuments.BuildJson(values);
        var version = FormatTimestamp(leased.UpdatedAt);
        for (var retry = 0; ; retry++)
        {
            var updated = await engine.UpdateDocumentConditionalAsync(
                SystemStore.SystemDb,
                CollectionName,
                leased.Id,
                patch,
                partial: true,
                expectedUpdatedAt: version,
                cancellationToken: cancellationToken);
            if (updated is StorageFailure && retry < 3 && leased.LeaseUntil is { } until)
            {
                var delay = TimeSpan.FromMilliseconds(100 << retry);
                if (timeProvider.GetUtcNow() + delay < until)
                {
                    await Task.Delay(delay, timeProvider, cancellationToken);
                    continue;
                }
            }

            return updated switch
            {
                StoredDocument document => OnUpdated(leased.Status, document),
                PreconditionFailed => new MailOutboxLeaseConflict(leased.Id),
                DocumentNotFound => new MailOutboxNotFound(leased.Id),
                CollectionNotFound => new MailOutboxNotFound(leased.Id),
                EngineValidationFailure v => new MailOutboxStorageFailure(v.Message),
                UniqueConstraintFailure u => new MailOutboxStorageFailure(u.Detail),
                ForeignKeyFailure fk => new MailOutboxStorageFailure(fk.Detail),
                StorageFailure s => new MailOutboxStorageFailure(s.Detail),
            };
        }
    }

    private MailOutboxRecord OnUpdated(string fromStatus, StoredDocument document)
    {
        var record = ToRecord(document);
        AdjustCounts(fromStatus, -1);
        AdjustCounts(record.Status, 1);
        return record;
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
            switch (removed)
            {
                case DocumentDeleted:
                    AdjustCounts(SystemDocuments.ReadRequiredString(document, "status"), -1);
                    deleted++;
                    break;
                case DocumentNotFound:
                    break;
                case CollectionNotFound:
                    break;
                case ForeignKeyFailure fk:
                    return new MailOutboxStorageFailure(fk.Detail);
                case StorageFailure s:
                    return new MailOutboxStorageFailure(s.Detail);
            }
        }

        return deleted;
    }

    private static string TruncateError(string value) =>
        string.IsNullOrEmpty(value)
            ? string.Empty
            : value.Length <= MaxErrorLength ? value : value[..MaxErrorLength];
}
