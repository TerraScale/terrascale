using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Transfers;

public sealed class TransferGate : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async ValueTask<IDisposable> EnterAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        return new Lease(_gate);
    }

    public void Dispose() => _gate.Dispose();

    private sealed class Lease(SemaphoreSlim gate) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                gate.Release();
            }
        }
    }
}

public readonly record struct SwitchCompleted(ProjectTransfer Transfer);

public readonly record struct SwitchRescheduled(ProjectTransfer Transfer, string Reason);

public readonly record struct SwitchCancelled(string Reason);

public readonly union SwitchOutcome(SwitchCompleted, SwitchRescheduled, SwitchCancelled, SystemStorageError);

public sealed partial class TransferSwitch(
    DocumentEngine engine,
    TransferStore store,
    SystemStore systemStore,
    AuthStore authStore,
    ProjectTeamStore team,
    CryptoService crypto,
    TransferService transfers,
    TransferFit fit,
    TransferAudit audit,
    TransferMail mail,
    ProjectAuthority authority,
    ProjectAuthorityClient client,
    OwnershipFence fence,
    TransferTiming timing,
    TimeProvider time,
    ILogger<TransferSwitch> logger)
{
    public const int QuietReschedules = 6;
    public const string PersonalName = "personal";
    public const string NoRoomPrefix = "no_room:";
    public const string AskAgainPrefix = "grew:";
    public const string RoomFoundReason = "room_found";
    public static readonly TimeSpan AskAgainWindow = TimeSpan.FromDays(2);
    public const string LateReason = "authority_was_down";
    public static readonly TimeSpan LateAfter = TimeSpan.FromMinutes(1);

    private const string FollowupMail = "mail";
    private const string FollowupInvoice = "invoice";

    public async ValueTask<SwitchOutcome> SwitchAsync(ProjectTransfer due, CancellationToken cancellationToken)
    {
        var loaded = await store.GetAsync(due.Id, cancellationToken);
        if (loaded is not ProjectTransfer { State: TransferStates.Scheduled } transfer)
        {
            return loaded switch
            {
                ProjectTransfer other => new SwitchCancelled(other.State),
                TransferNotFound => new SwitchCancelled("gone"),
                SystemStorageError s => s,
            };
        }

        if (transfer.Kind != TransferKinds.Admin
            && transfer.SwitchAt is { } planned
            && time.GetUtcNow() - planned > LateAfter
            && !string.Equals(transfer.RescheduleReason, LateReason, StringComparison.Ordinal))
        {
            return await RescheduleAsync(transfer, LateReason, cancellationToken, late: true);
        }

        var project = await systemStore.GetProjectFreshAsync(transfer.ProjectId, cancellationToken);
        switch (project)
        {
            case ProjectInfo found when !string.Equals(found.OwnerId, transfer.FromUserId, StringComparison.Ordinal):
                return await CancelAsync(transfer, "owner_changed", cancellationToken);
            case ProjectInfo:
                break;
            case SystemNotFound:
                return await CancelAsync(transfer, "project_gone", cancellationToken);
            case SystemStorageError s:
                return s;
        }

        if (project is not ProjectInfo current)
        {
            return await CancelAsync(transfer, "project_gone", cancellationToken);
        }

        if (await ReceiverProblemAsync(transfer, cancellationToken) is { } receiverProblem)
        {
            return receiverProblem switch
            {
                SwitchCancelled => await CancelAsync(transfer, "receiver_gone", cancellationToken),
                SystemStorageError s => s,
            };
        }

        switch (await fit.EvaluateAsync(current, transfer.ToUserId!, transfer, cancellationToken))
        {
            case TransferFitReport { Fits: false } report:
                return await RescheduleAsync(transfer, NoRoomPrefix + report.Blockers[0].Code, cancellationToken, report.Blockers[0]);
            case TransferFitReport report when TransferFit.NewCost(report, transfer) is { } cost:
                return await AskAgainAsync(transfer, cost, cancellationToken);
            case TransferFitReport when transfer.FenceStart is { } fenceStart && fenceStart > time.GetUtcNow() - timing.Lead:
                return await RescheduleAsync(transfer, RoomFoundReason, cancellationToken);
            case TransferFitReport:
                break;
            case SystemStorageError s:
                return s;
        }

        if (await authority.AllNodesCapableAsync(client, cancellationToken) is { } notReady)
        {
            return await RescheduleAsync(transfer, notReady.Code, cancellationToken);
        }

        await fence.ReloadAsync(cancellationToken);
        fence.Probe(new FenceRequest(transfer.Id, transfer.Version, Confirm: true), authority.Capability.Value);
        var acks = await transfers.FenceAcksAsync(transfer, cancellationToken, confirm: true);
        if (acks.CancelSaved)
        {
            var cancelled = await transfers.CancelSavedAsync(transfer.Id, cancellationToken);
            return cancelled.Status < StatusCodes.Status300MultipleChoices
                ? new SwitchCancelled(TransferStates.Cancelled)
                : new SwitchRescheduled(transfer, cancelled.Code ?? "cancel_pending");
        }

        if (acks.Missing is { } missing)
        {
            LogUnconfirmed(logger, transfer.Id, missing);
            return await RescheduleAsync(transfer, "fence_unconfirmed", cancellationToken);
        }

        return await CommitAsync(transfer, current, cancellationToken);
    }

    private readonly union ReceiverProblem(SwitchCancelled, SystemStorageError);

    private async ValueTask<ReceiverProblem?> ReceiverProblemAsync(ProjectTransfer transfer, CancellationToken cancellationToken)
    {
        if (transfer.ToUserId is not { Length: > 0 } receiverId)
        {
            return new SwitchCancelled("receiver_gone");
        }

        switch (await authStore.GetUserByIdAsync(receiverId, cancellationToken))
        {
            case UserInfo { EmailVerified: true } user when TransferService.IsRecipient(transfer, user.Email):
                break;
            case UserInfo:
            case UserNotFound:
                return new SwitchCancelled("receiver_gone");
            case SystemStorageError s:
                return s;
        }

        return await systemStore.IsUserDeletedAsync(receiverId, cancellationToken) switch
        {
            bool gone when gone => new SwitchCancelled("receiver_gone"),
            bool => null,
            SystemStorageError s => s,
        };
    }

    private async ValueTask<SwitchOutcome> CommitAsync(ProjectTransfer transfer, ProjectInfo project, CancellationToken cancellationToken)
    {
        var receiverId = transfer.ToUserId!;
        var now = time.GetUtcNow();
        var operations = new List<TransactionOperation>
        {
            TransferStore.UpdateOperation(transfer, new Dictionary<string, object?>
            {
                ["state"] = TransferStates.Completed,
                ["from_user"] = transfer.FromUserId,
                ["switched_at"] = TransferStore.Stamp(now),
                ["ended_at"] = TransferStore.Stamp(now),
            }),
            SystemStore.ProjectOwnerOperation(project.Id, receiverId, transfer.NewName, clearPersonal: project.IsPersonal),
            audit.CompletedOperation(transfer, transfer.PreviousOwnerRole, transfer.NewName is null ? null : project.Name),
        };
        if (project.IsPersonal)
        {
            switch (await PersonalNameAsync(transfer.FromUserId, project.Name, cancellationToken))
            {
                case string name:
                    operations.Add(SystemStore.PersonalProjectOperation(transfer.FromUserId, name));
                    break;
                case SystemStorageError s:
                    return s;
            }
        }

        switch (await MembershipOperationsAsync(transfer, project.Id, receiverId, now, cancellationToken))
        {
            case IReadOnlyList<TransactionOperation> membership:
                operations.AddRange(membership);
                break;
            case SystemStorageError s:
                return s;
        }

        if (!transfer.KeepPlanOverride)
        {
            switch (await ExistsAsync(BillingStore.ProjectPlanOverridesCol, project.Id, cancellationToken))
            {
                case true:
                    operations.Add(new TransactionOperation(TransactionOpKind.Delete, BillingStore.ProjectPlanOverridesCol, project.Id));
                    break;
                case false:
                    break;
                case null:
                    return new SystemStorageError("The project plan could not be read.");
            }
        }

        if (operations.Count > DocumentEngine.MaxTransactionOperations)
        {
            return new SystemStorageError("The switch has too many changes for one step.");
        }

        var committed = await engine.ExecuteTransactionAsync(SystemStore.SystemDb, new TransactionRequest(operations), cancellationToken);
        var failure = committed switch
        {
            TransactionResponse => null,
            CollectionNotFound nf => nf.Name,
            DocumentNotFound dnf => dnf.Id,
            EngineValidationFailure v => v.Message,
            UniqueConstraintFailure u => u.Detail,
            ForeignKeyFailure fk => fk.Detail,
            StorageFailure s => s.Detail,
        };
        if (failure is not null)
        {
            LogCommitFailed(logger, transfer.Id, failure);
            return committed is UniqueConstraintFailure
                ? await CancelAsync(transfer, "name_taken", cancellationToken)
                : new SystemStorageError(failure);
        }

        await fence.ReloadAsync(cancellationToken);
        LogCompleted(logger, transfer.Id, transfer.ProjectId);
        var completed = await store.GetAsync(transfer.Id, cancellationToken);
        var switched = completed is ProjectTransfer value ? value : transfer with { State = TransferStates.Completed, SwitchedAt = now };
        var done = await RecordLagAsync(switched, cancellationToken);
        await FollowUpAsync(done, cancellationToken);
        return new SwitchCompleted(done);
    }

    public async ValueTask FollowUpAsync(ProjectTransfer transfer, CancellationToken cancellationToken)
    {
        var done = (transfer.Followups ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries);
        if (!done.Contains(FollowupInvoice, StringComparer.Ordinal))
        {
            switch (await fit.SenderInvoiceMarkAsync(transfer.ProjectId, transfer.FromUserId, cancellationToken))
            {
                case InvoiceMark mark:
                    await audit.InvoiceReviewAsync(transfer, mark, cancellationToken);
                    break;
                case NoInvoiceMark:
                    break;
                case SystemStorageError:
                    return;
            }

            done = [.. done, FollowupInvoice];
            if (await store.UpdateAsync(transfer, new Dictionary<string, object?> { ["followups"] = string.Join(',', done) }, cancellationToken) is not ProjectTransfer marked)
            {
                return;
            }

            transfer = marked;
        }

        if (done.Contains(FollowupMail, StringComparer.Ordinal))
        {
            if (transfer is { LaggingNodes.Length: > 0, CaughtUpAt: null })
            {
                await CheckCatchUpAsync(transfer, cancellationToken);
            }

            return;
        }

        var emails = new List<string>();
        if (await systemStore.GetProjectFreshAsync(transfer.ProjectId, cancellationToken) is ProjectInfo project
            && await team.ListMembersAsync(project, cancellationToken) is IReadOnlyList<ProjectMemberInfo> members)
        {
            emails.AddRange(members
                .Where(member => member.UserId != transfer.FromUserId && member.UserId != transfer.ToUserId)
                .Select(static member => member.Email));
        }

        await mail.CompletedAsync(transfer, emails, cancellationToken);
        await store.UpdateAsync(transfer, new Dictionary<string, object?> { ["followups"] = string.Join(',', done.Append(FollowupMail)) }, cancellationToken);
    }

    private async ValueTask<SwitchOutcome> AskAgainAsync(ProjectTransfer transfer, TransferWarning cost, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var updated = await store.UpdateAsync(transfer, new Dictionary<string, object?>
        {
            ["state"] = TransferStates.Pending,
            ["to_user"] = null,
            ["accepted_at"] = null,
            ["switch_at"] = null,
            ["fence_start"] = null,
            ["new_name"] = null,
            ["accepted_costs"] = null,
            ["reschedule_reason"] = AskAgainPrefix + cost.Code,
            ["expires_at"] = TransferStore.Stamp(Max(transfer.ExpiresAt, now + AskAgainWindow)),
        }, cancellationToken);
        if (updated is not ProjectTransfer reopened)
        {
            return updated switch
            {
                TransferNotFound => new SwitchCancelled("gone"),
                TransferConflict c => new SwitchRescheduled(transfer, c.Code),
                SystemStorageError s => s,
                ProjectTransfer other => new SwitchRescheduled(other, cost.Code),
            };
        }

        await fence.ReloadAsync(cancellationToken);
        await audit.RescheduledAsync(reopened, AskAgainPrefix + cost.Code, cancellationToken);
        await mail.AskAgainAsync(reopened, cost, cancellationToken);
        LogAskAgain(logger, reopened.Id, cost.Code);
        return new SwitchRescheduled(reopened, AskAgainPrefix + cost.Code);
    }

    public static DateTimeOffset SwitchDeadline(ProjectTransfer transfer)
    {
        ArgumentNullException.ThrowIfNull(transfer);
        var acceptedAt = transfer.AcceptedAt ?? transfer.CreatedAt;
        return Max(transfer.ExpiresAt, acceptedAt + TimeSpan.FromHours(transfer.HoldHours) + TimeSpan.FromDays(1));
    }

    private async ValueTask<SwitchOutcome> RescheduleAsync(ProjectTransfer transfer, string reason, CancellationToken cancellationToken, TransferBlocker? noRoom = null, bool late = false)
    {
        var now = time.GetUtcNow();
        if (now >= SwitchDeadline(transfer) && reason != RoomFoundReason)
        {
            return await CancelAsync(transfer, noRoom is null ? "switch_unconfirmed" : reason, cancellationToken);
        }

        var moves = transfer.Reschedules + 1;
        var next = reason == RoomFoundReason
            ? now + (timing.RetryDelay > timing.Lead ? timing.RetryDelay : timing.Lead)
            : now + (moves > QuietReschedules && noRoom is null ? timing.StuckRetryDelay : timing.RetryDelay);
        var updated = await store.UpdateAsync(transfer, new Dictionary<string, object?>
        {
            ["switch_at"] = TransferStore.Stamp(next),
            ["fence_start"] = TransferStore.Stamp(noRoom is null ? next - timing.Lead : Max(next, SwitchDeadline(transfer))),
            ["reschedules"] = moves,
            ["reschedule_reason"] = reason,
        }, cancellationToken);
        if (updated is not ProjectTransfer moved)
        {
            return updated switch
            {
                TransferNotFound => new SwitchCancelled("gone"),
                TransferConflict c => new SwitchRescheduled(transfer, c.Code),
                SystemStorageError s => s,
                ProjectTransfer other => new SwitchRescheduled(other, reason),
            };
        }

        await fence.ReloadAsync(cancellationToken);
        await audit.RescheduledAsync(moved, reason, cancellationToken);
        if (late)
        {
            await mail.LateGraceAsync(moved, cancellationToken);
        }
        else if (noRoom is { } blocker)
        {
            if (!string.Equals(transfer.RescheduleReason, reason, StringComparison.Ordinal))
            {
                await mail.NoRoomAsync(moved, blocker, SwitchDeadline(moved), cancellationToken);
            }
        }
        else if (reason != RoomFoundReason && moves > QuietReschedules)
        {
            await mail.StuckAsync(moved, cancellationToken);
        }
        else if (reason != RoomFoundReason && moves == 1)
        {
            await mail.RescheduledAsync(moved, notify: true, cancellationToken);
        }

        LogRescheduled(logger, moved.Id, reason, next);
        return new SwitchRescheduled(moved, reason);
    }

    private async ValueTask<SwitchOutcome> CancelAsync(ProjectTransfer transfer, string reason, CancellationToken cancellationToken)
    {
        var system = new ProjectAuthorityCommand(ProjectAuthorityKinds.CancelTransfer, authority.AuthorityNodeName, string.Empty, string.Empty, transfer.ProjectId, transfer.Id);
        var reply = await transfers.EndAsync(transfer, TransferStates.Cancelled, system, reason, cancellationToken);
        LogCancelled(logger, transfer.Id, reason);
        return reply.Status < 400 ? new SwitchCancelled(reason) : new SystemStorageError(reply.Message ?? reason);
    }

    private readonly union OperationsOutcome(IReadOnlyList<TransactionOperation>, SystemStorageError);

    private async ValueTask<OperationsOutcome> MembershipOperationsAsync(ProjectTransfer transfer, string projectId, string receiverId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var operations = new List<TransactionOperation>();
        var receiverDocs = await MemberDocIdsAsync(projectId, receiverId, cancellationToken);
        var senderDocs = await MemberDocIdsAsync(projectId, transfer.FromUserId, cancellationToken);
        var senderEmail = await authStore.GetUserByIdAsync(transfer.FromUserId, cancellationToken) is UserInfo sender ? sender.Email : null;
        var invites = await team.ListPendingInvitesCreatedByAsync(projectId, transfer.FromUserId, senderEmail, cancellationToken);
        var joinedDuringHold = senderEmail is null
            ? (IdsOutcome)(IReadOnlyList<string>)[]
            : await JoinedDuringHoldAsync(projectId, senderEmail, transfer.AcceptedAt ?? transfer.CreatedAt, cancellationToken);
        if (joinedDuringHold is SystemStorageError joinedFailure)
        {
            return joinedFailure;
        }

        foreach (var id in joinedDuringHold is IReadOnlyList<string> joined ? joined : [])
        {
            operations.Add(new TransactionOperation(TransactionOpKind.Delete, ProjectTeamStore.MembersCollection, id));
        }

        if (receiverDocs is SystemStorageError receiverFailure)
        {
            return receiverFailure;
        }

        if (senderDocs is SystemStorageError senderFailure)
        {
            return senderFailure;
        }

        if (invites is SystemStorageError inviteFailure)
        {
            return inviteFailure;
        }

        foreach (var id in receiverDocs is IReadOnlyList<string> ids ? ids : [])
        {
            operations.Add(new TransactionOperation(TransactionOpKind.Delete, ProjectTeamStore.MembersCollection, id));
        }

        var senderMemberId = ProjectTeamStore.MembershipDocumentId(projectId, transfer.FromUserId);
        foreach (var id in senderDocs is IReadOnlyList<string> stale ? stale : [])
        {
            if (!string.Equals(id, senderMemberId, StringComparison.Ordinal) || transfer.PreviousOwnerRole == PreviousOwnerRoles.Leave)
            {
                operations.Add(new TransactionOperation(TransactionOpKind.Delete, ProjectTeamStore.MembersCollection, id));
            }
        }

        if (transfer.PreviousOwnerRole != PreviousOwnerRoles.Leave)
        {
            operations.Add(new TransactionOperation(TransactionOpKind.Upsert, ProjectTeamStore.MembersCollection, senderMemberId, SystemDocuments.BuildJson(new Dictionary<string, object?>
            {
                ["project_id"] = projectId,
                ["user_id"] = transfer.FromUserId,
                ["role"] = transfer.PreviousOwnerRole,
                ["invited_by"] = receiverId,
                ["created_at"] = SystemDocuments.Timestamp(now),
                ["grant_id"] = crypto.GenerateUrlSafeToken(16),
            })));
        }

        foreach (var invite in invites is IReadOnlyList<ProjectInviteInfo> pending ? pending : [])
        {
            operations.Add(new TransactionOperation(TransactionOpKind.Delete, ProjectTeamStore.InvitesCollection, invite.Id));
        }

        return operations;
    }

    private readonly union IdsOutcome(IReadOnlyList<string>, SystemStorageError);

    private async ValueTask<IdsOutcome> JoinedDuringHoldAsync(string projectId, string senderEmail, DateTimeOffset acceptedAt, CancellationToken cancellationToken) =>
        await engine.QueryAsync(
            SystemStore.SystemDb,
            ProjectTeamStore.MembersCollection,
            new QueryRequest(
                Where: new FilterNode(FilterOperator.And, Children:
                [
                    new FilterNode(FilterOperator.Eq, "project_id", SystemDocuments.ToElement(projectId)),
                    new FilterNode(FilterOperator.Eq, "invited_by", SystemDocuments.ToElement(senderEmail)),
                    new FilterNode(FilterOperator.Gte, "created_at", SystemDocuments.ToElement(SystemDocuments.Timestamp(acceptedAt))),
                ]),
                Select: ["id"],
                Limit: 200,
                IncludeTotal: false),
            cancellationToken) switch
        {
            QueryResponse response => response.Items.Select(static item => item.Id).ToArray(),
            CollectionNotFound => Array.Empty<string>(),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };

    private async ValueTask<IdsOutcome> MemberDocIdsAsync(string projectId, string userId, CancellationToken cancellationToken) =>
        await engine.QueryAsync(
            SystemStore.SystemDb,
            ProjectTeamStore.MembersCollection,
            new QueryRequest(
                Where: new FilterNode(FilterOperator.And, Children:
                [
                    new FilterNode(FilterOperator.Eq, "project_id", SystemDocuments.ToElement(projectId)),
                    new FilterNode(FilterOperator.Eq, "user_id", SystemDocuments.ToElement(userId)),
                ]),
                Select: ["id"],
                Limit: 10,
                IncludeTotal: false),
            cancellationToken) switch
        {
            QueryResponse response => response.Items.Select(static item => item.Id).ToArray(),
            CollectionNotFound => Array.Empty<string>(),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };

    private async ValueTask<bool?> ExistsAsync(string collection, string id, CancellationToken cancellationToken) =>
        await engine.GetDocumentAsync(SystemStore.SystemDb, collection, id, cancellationToken: cancellationToken) switch
        {
            StoredDocument => true,
            DocumentNotFound => false,
            CollectionNotFound => false,
            EngineValidationFailure => null,
            StorageFailure => null,
        };

    private readonly union NameOutcome(string, SystemStorageError);

    private async ValueTask<NameOutcome> PersonalNameAsync(string ownerId, string movedName, CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= 20; attempt++)
        {
            var candidate = attempt == 1 ? PersonalName : $"{PersonalName}_{attempt}";
            if (string.Equals(candidate, movedName, StringComparison.Ordinal))
            {
                return candidate;
            }

            switch (await systemStore.OwnerHasProjectNamedAsync(ownerId, candidate, cancellationToken))
            {
                case false:
                    return candidate;
                case true:
                    break;
                case null:
                    return new SystemStorageError("Project names could not be read.");
            }
        }

        return $"{PersonalName}_{Guid.CreateVersion7():N}"[..40];
    }

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    [LoggerMessage(EventId = 8361, Level = LogLevel.Information, Message = "Transfer {TransferId} of project {ProjectId} switched owner")]
    private static partial void LogCompleted(ILogger logger, string transferId, string projectId);

    [LoggerMessage(EventId = 8362, Level = LogLevel.Warning, Message = "Transfer {TransferId} moved ({Reason}); next try at {Next}")]
    private static partial void LogRescheduled(ILogger logger, string transferId, string reason, DateTimeOffset next);

    [LoggerMessage(EventId = 8363, Level = LogLevel.Warning, Message = "Transfer {TransferId} cancelled at switch: {Reason}")]
    private static partial void LogCancelled(ILogger logger, string transferId, string reason);

    [LoggerMessage(EventId = 8364, Level = LogLevel.Warning, Message = "Transfer {TransferId} switch commit failed: {Failure}")]
    private static partial void LogCommitFailed(ILogger logger, string transferId, string failure);

    [LoggerMessage(EventId = 8366, Level = LogLevel.Information, Message = "Transfer {TransferId} goes back to the receiver because the project grew ({Code})")]
    private static partial void LogAskAgain(ILogger logger, string transferId, string code);

    [LoggerMessage(EventId = 8365, Level = LogLevel.Warning, Message = "Transfer {TransferId} fence not confirmed by {Nodes}")]
    private static partial void LogUnconfirmed(ILogger logger, string transferId, string nodes);
}
