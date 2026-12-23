using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Transfers;

public static class TransferAuditActions
{
    public const string Offered = "transfer.offered";
    public const string Cancelled = "transfer.cancelled";
    public const string Declined = "transfer.declined";
    public const string Expired = "transfer.expired";
    public const string Accepted = "transfer.accepted";
    public const string Rescheduled = "transfer.rescheduled";
    public const string Completed = "transfer.completed";
    public const string LateWriteReverted = "transfer.late_write_reverted";
    public const string InheritedAccessReviewed = "inherited_access.reviewed";
    public const string InvoiceReview = "transfer.invoice_review";
    public const string Target = "ownership_transfer";
}

public sealed partial class TransferAudit(DocumentEngine engine, TimeProvider time, ILogger<TransferAudit> logger)
{
    public async ValueTask OfferedAsync(ProjectTransfer transfer, ProjectAuthorityCommand command, CancellationToken cancellationToken)
    {
        await InsertAsync(Entry(transfer, command, TransferAuditActions.Offered, AuditStore.Details(
            ("kind", transfer.Kind),
            ("expires_at", transfer.ExpiresAt.ToString("O")),
            ("reason", transfer.AdminReason))), cancellationToken);
        if (transfer.Kind != TransferKinds.Admin)
        {
            return;
        }

        var platform = Entry(transfer, command, TransferAuditActions.Offered, AuditStore.Details(
            ("kind", transfer.Kind),
            ("project", transfer.ProjectId),
            ("from_user", transfer.FromUserId),
            ("to", transfer.ToEmail),
            ("reason", transfer.AdminReason),
            ("proof", transfer.AdminProof),
            ("keep_plan_override", transfer.KeepPlanOverride ? "true" : "false")));
        platform["project_id"] = PlatformIdentity.ProjectId;
        await InsertAsync(platform, cancellationToken);
    }

    public ValueTask AcceptedAsync(ProjectTransfer transfer, ProjectAuthorityCommand command, CancellationToken cancellationToken) =>
        InsertAsync(Entry(transfer, command, TransferAuditActions.Accepted, AuditStore.Details(
            ("switch_at", transfer.SwitchAt?.ToString("O")),
            ("hold_hours", transfer.HoldHours.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ("previous_owner_role", transfer.PreviousOwnerRole))), cancellationToken);

    public ValueTask EndedAsync(ProjectTransfer transfer, ProjectAuthorityCommand command, string? reason, CancellationToken cancellationToken)
    {
        var action = string.Equals(transfer.State, TransferStates.Declined, StringComparison.Ordinal) ? TransferAuditActions.Declined
            : string.Equals(transfer.State, TransferStates.Expired, StringComparison.Ordinal) ? TransferAuditActions.Expired
            : TransferAuditActions.Cancelled;
        return InsertAsync(Entry(transfer, command, action, AuditStore.Details(("reason", reason))), cancellationToken);
    }

    public ValueTask RescheduledAsync(ProjectTransfer transfer, string reason, CancellationToken cancellationToken) =>
        InsertAsync(SystemEntry(transfer, TransferAuditActions.Rescheduled, AuditStore.Details(
            ("switch_at", transfer.SwitchAt?.ToString("O")),
            ("reason", reason))), cancellationToken);

    public ValueTask InvoiceReviewAsync(ProjectTransfer transfer, InvoiceMark mark, CancellationToken cancellationToken)
    {
        var platform = SystemEntry(transfer, TransferAuditActions.InvoiceReview, AuditStore.Details(
            ("project", transfer.ProjectId),
            ("from_user", transfer.FromUserId),
            ("switched_at", transfer.SwitchedAt?.ToString("O")),
            ("requests_this_month", mark.MonthlyRequests.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ("storage_bytes", mark.StorageBytes.ToString(System.Globalization.CultureInfo.InvariantCulture))));
        platform["project_id"] = PlatformIdentity.ProjectId;
        return InsertAsync(platform, cancellationToken);
    }

    public ValueTask LateWriteRevertedAsync(ProjectTransfer transfer, string collection, string documentId, string node, CancellationToken cancellationToken) =>
        InsertAsync(SystemEntry(transfer, TransferAuditActions.LateWriteReverted, AuditStore.Details(
            ("collection", collection),
            ("document", documentId),
            ("node", node))), cancellationToken);

    public ValueTask InheritedAccessReviewedAsync(string projectId, string transferId, string actorId, string actorEmail, CancellationToken cancellationToken) =>
        InsertAsync(new Dictionary<string, object?>
        {
            ["project_id"] = projectId,
            ["actor_type"] = AuditActors.User,
            ["actor_id"] = actorId,
            ["actor_label"] = Truncate(actorEmail),
            ["action"] = TransferAuditActions.InheritedAccessReviewed,
            ["target_type"] = TransferAuditActions.Target,
            ["target_id"] = transferId,
            ["created_at"] = SystemDocuments.Timestamp(time.GetUtcNow()),
        }, cancellationToken);

    public TransactionOperation CompletedOperation(ProjectTransfer transfer, string previousOwnerRole, string? previousName)
    {
        var values = SystemEntry(transfer, TransferAuditActions.Completed, AuditStore.Details(
            ("from_user", transfer.FromUserId),
            ("to_user", transfer.ToUserId),
            ("previous_owner_role", previousOwnerRole),
            ("previous_name", previousName),
            ("new_name", transfer.NewName),
            ("kind", transfer.Kind)));
        return new TransactionOperation(TransactionOpKind.Create, AuditStore.Collection, Guid.CreateVersion7().ToString("N"), SystemDocuments.BuildJson(values));
    }

    private Dictionary<string, object?> Entry(ProjectTransfer transfer, ProjectAuthorityCommand command, string action, Dictionary<string, string> details)
    {
        if (command.ActorUserId.Length == 0)
        {
            return SystemEntry(transfer, action, details);
        }

        var values = Base(transfer, action, details);
        values["actor_type"] = AuditActors.User;
        values["actor_id"] = command.ActorUserId;
        values["actor_label"] = Truncate(command.ActorEmail);
        return values;
    }

    private Dictionary<string, object?> SystemEntry(ProjectTransfer transfer, string action, Dictionary<string, string> details)
    {
        var values = Base(transfer, action, details);
        values["actor_type"] = AuditActors.System;
        values["actor_id"] = AuditActors.System;
        values["actor_label"] = AuditActors.System;
        return values;
    }

    private Dictionary<string, object?> Base(ProjectTransfer transfer, string action, Dictionary<string, string> details)
    {
        details["transfer"] = transfer.Id;
        return new Dictionary<string, object?>
        {
            ["project_id"] = transfer.ProjectId,
            ["action"] = action,
            ["target_type"] = TransferAuditActions.Target,
            ["target_id"] = transfer.Id,
            ["created_at"] = SystemDocuments.Timestamp(time.GetUtcNow()),
            ["metadata_json"] = JsonSerializer.Serialize(details, ServerJson.Options),
        };
    }

    private static string Truncate(string value) =>
        value.Length <= AuditStore.MaxLabelLength ? value : value[..AuditStore.MaxLabelLength];

    private async ValueTask InsertAsync(Dictionary<string, object?> values, CancellationToken cancellationToken)
    {
        var inserted = await engine.InsertDocumentAsync(SystemStore.SystemDb, AuditStore.Collection, SystemDocuments.BuildJson(values), cancellationToken: cancellationToken);
        var failure = inserted switch
        {
            StoredDocument => null,
            CollectionNotFound nf => nf.Name,
            DocumentNotFound dnf => dnf.Id,
            EngineValidationFailure v => v.Message,
            UniqueConstraintFailure u => u.Detail,
            ForeignKeyFailure fk => fk.Detail,
            StorageFailure s => s.Detail,
        };
        if (failure is not null)
        {
            LogAuditFailed(logger, values["action"] as string ?? string.Empty, failure);
        }
    }

    [LoggerMessage(EventId = 8341, Level = LogLevel.Warning, Message = "Transfer audit entry {Action} was not recorded: {Failure}")]
    private static partial void LogAuditFailed(ILogger logger, string action, string failure);
}
