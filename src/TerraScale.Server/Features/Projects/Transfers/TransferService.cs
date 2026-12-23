using System.Text.Json;
using System.Text.RegularExpressions;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Auth.Mfa;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Transfers;

public sealed record TransferCreatePayload(string ToEmail, string PreviousOwnerRole, string? Note, string? AdminReason = null, string? AdminProof = null, bool KeepPlanOverride = false);

public sealed record TransferAcceptPayload(string ConfirmName, string? PreviousOwnerRole, string? NewName);

public sealed record TransferTokenPayload(string Token);

public sealed partial class TransferService(
    TransferStore store,
    SystemStore systemStore,
    AuthStore authStore,
    MfaStore mfaStore,
    CryptoService crypto,
    TransferFit fit,
    TransferMail mail,
    TransferAudit audit,
    ProjectAuthority authority,
    ProjectAuthorityClient client,
    OwnershipFence fence,
    TransferCancelWishes wishes,
    TransferTiming timing,
    TimeProvider time,
    ILogger<TransferService> logger)
{
    public static readonly TimeSpan OfferLifetime = TimeSpan.FromDays(7);
    public static readonly TimeSpan SecurityChangeWindow = TimeSpan.FromDays(7);
    public const int DefaultHoldHours = 24;
    public const int AdminHoldHours = 72;
    public const int MaxNoteLength = 140;
    public const int MaxOffersPerDay = 10;
    public const int MaxUnknownRecipientOffersPerDay = 3;
    public const int MaxOpenOffers = 10;

    public const string CancelTokenPrefix = "tsxc_";
    public const string BlockTokenPrefix = "tsxb_";

    [GeneratedRegex(@"^[\p{L}\p{N} .,;:!?'()\-]*$")]
    private static partial Regex NoteCharacters();

    public static string? NoteProblem(string? note)
    {
        if (note is null || note.Trim().Length == 0)
        {
            return null;
        }

        var trimmed = note.Trim();
        if (trimmed.Length > MaxNoteLength)
        {
            return $"The note can be at most {MaxNoteLength} characters.";
        }

        if (trimmed.Contains("://", StringComparison.Ordinal) || trimmed.Contains("www.", StringComparison.OrdinalIgnoreCase) || trimmed.Contains('@', StringComparison.Ordinal))
        {
            return "The note cannot contain links or email addresses.";
        }

        return NoteCharacters().IsMatch(trimmed) ? null : "The note can contain letters, numbers, spaces and basic punctuation only.";
    }

    public static string? CleanNote(string? note) => note is { } text && text.Trim().Length > 0 ? text.Trim() : null;

    public async ValueTask<ProjectAuthorityReply> CreateAsync(ProjectAuthorityCommand command, TransferCreatePayload payload, bool asAdmin, CancellationToken cancellationToken)
    {
        if (command.ProjectId is not { Length: > 0 } projectId)
        {
            return ProjectRouter.Error(StatusCodes.Status400BadRequest, "validation_error", "A project is required.");
        }

        var project = await systemStore.GetProjectFreshAsync(projectId, cancellationToken);
        if (project is not ProjectInfo found)
        {
            return project switch
            {
                SystemNotFound => ProjectRouter.Error(StatusCodes.Status404NotFound, "project_not_found", "Project not found."),
                SystemStorageError s => ProjectRouter.Storage(s),
                ProjectInfo => ProjectRouter.Storage(new SystemStorageError("The project could not be read.")),
            };
        }

        if (found.IsPlatform || PlatformIdentity.IsPlatformProject(found.Id))
        {
            return ProjectRouter.Error(StatusCodes.Status403Forbidden, "transfer_not_allowed", "The internal terrascale project cannot be transferred.");
        }

        if (!asAdmin && !string.Equals(found.OwnerId, command.ActorUserId, StringComparison.Ordinal))
        {
            return ProjectRouter.Error(StatusCodes.Status403Forbidden, "owner_only", "Only the project owner can transfer it.");
        }

        if (AccountRules.NormalizeEmail(payload.ToEmail) is not { } toEmail)
        {
            return ProjectRouter.Error(StatusCodes.Status400BadRequest, "validation_error", "A valid email address is required.");
        }

        if (NoteProblem(payload.Note) is { } noteProblem)
        {
            return ProjectRouter.Error(StatusCodes.Status400BadRequest, "validation_error", noteProblem);
        }

        var owner = await authStore.GetUserByIdAsync(found.OwnerId, cancellationToken);
        if (owner is not UserInfo sender)
        {
            return owner switch
            {
                UserNotFound => ProjectRouter.Error(StatusCodes.Status409Conflict, "owner_missing", "The project owner no longer exists."),
                SystemStorageError s => ProjectRouter.Storage(s),
                UserInfo => ProjectRouter.Storage(new SystemStorageError("The owner could not be read.")),
            };
        }

        if (!asAdmin && !sender.EmailVerified)
        {
            return ProjectRouter.Error(StatusCodes.Status403Forbidden, "email_unverified", "Verify your email address before transferring a project.");
        }

        if (string.Equals(AccountRules.NormalizeEmail(sender.Email), toEmail, StringComparison.Ordinal))
        {
            return ProjectRouter.Error(StatusCodes.Status400BadRequest, "validation_error", "This account already owns the project. Enter the email address of the receiving account.");
        }

        var refusal = await CreateRefusalAsync(found, sender, toEmail, asAdmin, cancellationToken);
        if (refusal is { } refused)
        {
            return refused;
        }

        var recipient = await systemStore.FindUserByEmailAsync(toEmail, cancellationToken);
        if (recipient is SystemStorageError recipientFailure)
        {
            return ProjectRouter.Storage(recipientFailure);
        }

        var known = recipient is UserInfo;
        var unknownLimitReached = await UnknownRecipientLimitReachedAsync(command.ActorUserId, cancellationToken);
        var blocked = (await store.IsBlockedAsync(EmailHash(toEmail), cancellationToken) ?? false)
            || (!asAdmin && !known && unknownLimitReached);
        var holdHours = asAdmin ? AdminHoldHours : await HoldHoursAsync(found.OwnerId, command.SecondFactor, cancellationToken);
        var cancelToken = crypto.GenerateSecretToken(CancelTokenPrefix);
        var blockToken = crypto.GenerateSecretToken(BlockTokenPrefix);
        var now = time.GetUtcNow();
        var values = new Dictionary<string, object?>
        {
            ["project_id"] = found.Id,
            ["project_name"] = found.Name,
            ["kind"] = asAdmin ? TransferKinds.Admin : TransferKinds.User,
            ["state"] = TransferStates.Pending,
            ["from_user"] = found.OwnerId,
            ["from_name"] = DisplayName(sender),
            ["to_email"] = toEmail,
            ["previous_owner_role"] = payload.PreviousOwnerRole,
            ["note"] = asAdmin ? null : CleanNote(payload.Note),
            ["personal"] = found.IsPersonal,
            ["created_at"] = TransferStore.Stamp(now),
            ["expires_at"] = TransferStore.Stamp(now + OfferLifetime),
            ["hold_hours"] = (long)holdHours,
            ["reschedules"] = 0L,
            ["cancel_token_hash"] = crypto.HashToken(cancelToken),
            ["cancel_token_secret"] = crypto.EncryptSecret(cancelToken),
            ["block_token_hash"] = crypto.HashToken(blockToken),
            ["admin_actor"] = asAdmin ? command.ActorUserId : null,
            ["admin_reason"] = asAdmin ? payload.AdminReason : null,
            ["admin_proof"] = asAdmin ? payload.AdminProof : null,
            ["keep_plan_override"] = asAdmin && payload.KeepPlanOverride,
            ["reminded"] = blocked ? "suppressed" : null,
        };
        var inserted = await store.InsertAsync(values, cancellationToken);
        if (inserted is not ProjectTransfer transfer)
        {
            return Failed(inserted);
        }

        await fence.ReloadAsync(cancellationToken);
        await audit.OfferedAsync(transfer, command, cancellationToken);
        await mail.OfferedAsync(transfer, sender, known, blocked, cancelToken, blockToken, cancellationToken);
        LogOffered(logger, transfer.Id, transfer.ProjectId, transfer.Kind);
        return ProjectRouter.Ok(ToView(transfer, command.ActorUserId, outgoing: true), StatusCodes.Status201Created);
    }

    private async ValueTask<ProjectAuthorityReply?> CreateRefusalAsync(ProjectInfo project, UserInfo sender, string toEmail, bool asAdmin, CancellationToken cancellationToken)
    {
        var open = await store.ListOpenForProjectAsync(project.Id, cancellationToken);
        if (open is SystemStorageError openFailure)
        {
            return ProjectRouter.Storage(openFailure);
        }

        if (open is IReadOnlyList<ProjectTransfer> { Count: > 0 })
        {
            return ProjectRouter.Error(StatusCodes.Status409Conflict, "transfer_exists", "This project already has an open transfer. Cancel it before starting a new one.");
        }

        if (!asAdmin)
        {
            var sent = await store.ListFromUserAsync(sender.Id, cancellationToken);
            if (sent is SystemStorageError sentFailure)
            {
                return ProjectRouter.Storage(sentFailure);
            }

            var mine = sent is IReadOnlyList<ProjectTransfer> list ? list : [];
            var now = time.GetUtcNow();
            if (mine.Count(static item => item.IsOpen) >= MaxOpenOffers)
            {
                return ProjectRouter.Error(StatusCodes.Status429TooManyRequests, "transfer_rate_limited", $"You can have at most {MaxOpenOffers} open transfers. Cancel one or wait until one ends.");
            }

            if (mine.Count(item => item.CreatedAt >= now.AddDays(-1)) >= MaxOffersPerDay)
            {
                return ProjectRouter.Error(StatusCodes.Status429TooManyRequests, "transfer_rate_limited", $"You can start at most {MaxOffersPerDay} transfers per day. Try again tomorrow.");
            }
        }

        var blockers = await fit.SenderBlockersAsync(project, cancellationToken);
        return blockers switch
        {
            IReadOnlyList<TransferBlocker> { Count: > 0 } list => ProjectRouter.Error(
                list[0].Code == TransferFit.PastDueCode ? StatusCodes.Status402PaymentRequired : StatusCodes.Status409Conflict,
                list[0].Code,
                list[0].Message,
                new { blockers = list }),
            IReadOnlyList<TransferBlocker> => null,
            SystemStorageError s => ProjectRouter.Storage(s),
        };
    }

    private async ValueTask<bool> UnknownRecipientLimitReachedAsync(string actor, CancellationToken cancellationToken)
    {
        var sent = await store.ListFromUserAsync(actor, cancellationToken);
        if (sent is not IReadOnlyList<ProjectTransfer> list)
        {
            return true;
        }

        var since = time.GetUtcNow().AddDays(-1);
        var unknown = 0;
        foreach (var item in list.Where(item => item.CreatedAt >= since))
        {
            if (await systemStore.FindUserByEmailAsync(item.ToEmail, cancellationToken) is UserNotFound)
            {
                unknown++;
            }
        }

        return unknown >= MaxUnknownRecipientOffersPerDay;
    }

    private async ValueTask<int> HoldHoursAsync(string senderId, bool secondFactor, CancellationToken cancellationToken)
    {
        if (!secondFactor)
        {
            return DefaultHoldHours;
        }

        var since = time.GetUtcNow() - SecurityChangeWindow;
        var changed = await systemStore.LastAccountChangeAsync(senderId, cancellationToken);
        if (changed is not DateTimeOffset updated || updated >= since)
        {
            return DefaultHoldHours;
        }

        var status = await mfaStore.GetStatusAsync(senderId, cancellationToken);
        return status is MfaStatusResponse { Enabled: true, EnabledAt: { } enabledAt } && enabledAt < since ? 0 : DefaultHoldHours;
    }

    public async ValueTask<ProjectAuthorityReply> DeclineAsync(ProjectAuthorityCommand command, CancellationToken cancellationToken)
    {
        var loaded = await LoadAsync(command.TransferId, cancellationToken);
        if (loaded is not ProjectTransfer transfer)
        {
            return Failed(loaded);
        }

        switch (await TransferHttp.VerifiedEmailAsync(authStore, command.ActorUserId, cancellationToken))
        {
            case RecipientEmail verified when IsRecipient(transfer, verified.Email):
                break;
            case RecipientEmail:
                return NotFound();
            case SystemStorageError s:
                return ProjectRouter.Storage(s);
        }

        if (!transfer.IsOpen)
        {
            return ProjectRouter.Error(StatusCodes.Status409Conflict, "transfer_closed", $"This transfer is already {transfer.State}.");
        }

        return await EndAsync(transfer, TransferStates.Declined, command, null, cancellationToken);
    }

    public async ValueTask<ProjectAuthorityReply> CancelAsync(ProjectAuthorityCommand command, bool asAdmin, CancellationToken cancellationToken)
    {
        var target = command.TransferId is { Length: > 0 } id
            ? await LoadAsync(id, cancellationToken)
            : await OpenForProjectAsync(command.ProjectId, cancellationToken);
        if (target is not ProjectTransfer transfer)
        {
            return Failed(target);
        }

        var allowed = asAdmin || string.Equals(transfer.FromUserId, command.ActorUserId, StringComparison.Ordinal);
        if (!allowed)
        {
            return NotFound();
        }

        if (!asAdmin && transfer.Kind == TransferKinds.Admin)
        {
            return AdminOnly();
        }

        if (!transfer.IsOpen)
        {
            return ProjectRouter.Error(StatusCodes.Status409Conflict, "transfer_closed", $"This transfer is already {transfer.State}.");
        }

        return await EndAsync(transfer, TransferStates.Cancelled, command, null, cancellationToken);
    }

    public async ValueTask<ProjectAuthorityReply> CancelByTokenAsync(ProjectAuthorityCommand command, TransferTokenPayload payload, CancellationToken cancellationToken)
    {
        if (!payload.Token.StartsWith(CancelTokenPrefix, StringComparison.Ordinal))
        {
            return ProjectRouter.Error(StatusCodes.Status404NotFound, "transfer_not_found", "This link is not valid any more.");
        }

        var found = await store.FindByTokenHashAsync("cancel_token_hash", crypto.HashToken(payload.Token), cancellationToken);
        if (found is not ProjectTransfer transfer)
        {
            return Failed(found);
        }

        if (!transfer.IsOpen)
        {
            return ProjectRouter.Ok(new TransferCancelled(transfer.State == TransferStates.Cancelled, transfer.Id, transfer.State));
        }

        if (transfer.Kind == TransferKinds.Admin)
        {
            return AdminOnly();
        }

        return await EndAsync(transfer, TransferStates.Cancelled, command with { ActorUserId = transfer.FromUserId }, "mail_link", cancellationToken);
    }

    public async ValueTask<ProjectAuthorityReply> BlockByTokenAsync(ProjectAuthorityCommand command, TransferTokenPayload payload, CancellationToken cancellationToken)
    {
        if (!payload.Token.StartsWith(BlockTokenPrefix, StringComparison.Ordinal))
        {
            return ProjectRouter.Error(StatusCodes.Status404NotFound, "transfer_not_found", "This link is not valid any more.");
        }

        var found = await store.FindByTokenHashAsync("block_token_hash", crypto.HashToken(payload.Token), cancellationToken);
        if (found is not ProjectTransfer transfer)
        {
            return Failed(found);
        }

        var blocked = await store.BlockAsync(EmailHash(transfer.ToEmail), cancellationToken);
        if (blocked is { } failure)
        {
            return ProjectRouter.Storage(failure);
        }

        if (transfer.IsOpen && transfer.State == TransferStates.Pending)
        {
            await EndAsync(transfer, TransferStates.Declined, command with { ActorUserId = string.Empty, ActorEmail = transfer.ToEmail }, "blocked", cancellationToken);
        }

        return ProjectRouter.Ok(new TransferBlockState(true));
    }

    public async ValueTask<ProjectAuthorityReply> UnblockAsync(ProjectAuthorityCommand command, CancellationToken cancellationToken)
    {
        if (AccountRules.NormalizeEmail(command.ActorEmail) is not { } email)
        {
            return ProjectRouter.Error(StatusCodes.Status400BadRequest, "validation_error", "Your account has no email address.");
        }

        var removed = await store.UnblockAsync(EmailHash(email), cancellationToken);
        return removed is { } failure ? ProjectRouter.Storage(failure) : ProjectRouter.Ok(new TransferBlockState(false));
    }

    internal async ValueTask CancelOpenForDeletedProjectAsync(string projectId, ProjectAuthorityCommand command, CancellationToken cancellationToken)
    {
        var listed = await store.ListOpenForProjectAsync(projectId, cancellationToken);
        if (listed is not IReadOnlyList<ProjectTransfer> open)
        {
            return;
        }

        foreach (var transfer in open)
        {
            await EndAsync(transfer, TransferStates.Cancelled, command, "project_deleted", cancellationToken);
        }
    }

    internal async ValueTask<ProjectAuthorityReply> EndAsync(ProjectTransfer transfer, string state, ProjectAuthorityCommand command, string? reason, CancellationToken cancellationToken)
    {
        var updated = await store.UpdateAsync(transfer, new Dictionary<string, object?>
        {
            ["state"] = state,
            ["ended_at"] = TransferStore.Stamp(time.GetUtcNow()),
            ["reschedule_reason"] = reason ?? transfer.RescheduleReason,
        }, cancellationToken);
        if (updated is not ProjectTransfer ended)
        {
            return Failed(updated);
        }

        await fence.ReloadAsync(cancellationToken);
        await audit.EndedAsync(ended, command, reason, cancellationToken);
        await mail.EndedAsync(ended, cancellationToken);
        return ProjectRouter.Ok(new TransferCancelled(state == TransferStates.Cancelled, ended.Id, ended.State));
    }

    internal async ValueTask<TransferLookupOutcome> LoadAsync(string? transferId, CancellationToken cancellationToken)
    {
        if (transferId is not { Length: > 0 } id)
        {
            return new TransferNotFound("Transfer not found.");
        }

        var loaded = await store.GetAsync(id, cancellationToken);
        return loaded is ProjectTransfer { IsOpen: true, State: TransferStates.Pending } pending && pending.ExpiresAt <= time.GetUtcNow()
            ? await ExpireAsync(pending, cancellationToken)
            : loaded;
    }

    private async ValueTask<TransferLookupOutcome> OpenForProjectAsync(string? projectId, CancellationToken cancellationToken)
    {
        if (projectId is not { Length: > 0 } id)
        {
            return new TransferNotFound("Transfer not found.");
        }

        var open = await store.ListOpenForProjectAsync(id, cancellationToken);
        return open switch
        {
            IReadOnlyList<ProjectTransfer> { Count: > 0 } items => items[0],
            IReadOnlyList<ProjectTransfer> => new TransferNotFound("This project has no open transfer."),
            SystemStorageError s => s,
        };
    }

    internal async ValueTask<TransferLookupOutcome> ExpireAsync(ProjectTransfer transfer, CancellationToken cancellationToken)
    {
        var updated = await store.UpdateAsync(transfer, new Dictionary<string, object?>
        {
            ["state"] = TransferStates.Expired,
            ["ended_at"] = TransferStore.Stamp(time.GetUtcNow()),
        }, cancellationToken);
        if (updated is ProjectTransfer expired)
        {
            await fence.ReloadAsync(cancellationToken);
            await audit.EndedAsync(expired, new ProjectAuthorityCommand(ProjectAuthorityKinds.CancelTransfer, authority.AuthorityNodeName, string.Empty, string.Empty), "expired", cancellationToken);
            await mail.EndedAsync(expired, cancellationToken);
            return expired;
        }

        return updated switch
        {
            TransferNotFound nf => nf,
            TransferConflict => await store.GetAsync(transfer.Id, cancellationToken),
            SystemStorageError s => s,
            ProjectTransfer moved => moved,
        };
    }

    public static bool IsRecipient(ProjectTransfer transfer, string? email) =>
        AccountRules.NormalizeEmail(email) is { } normalized && string.Equals(normalized, transfer.ToEmail, StringComparison.Ordinal);

    public string EmailHash(string normalizedEmail) => crypto.HashToken("transfer-block:" + normalizedEmail);

    public static string DisplayName(UserInfo user) => user.Name is { Length: > 0 } name ? name : user.Email;

    public static TransferView ToView(ProjectTransfer transfer, string viewerUserId, bool outgoing) =>
        new(
            transfer.Id,
            transfer.ProjectId,
            transfer.ProjectName,
            transfer.Kind,
            transfer.State,
            outgoing ? "outgoing" : "incoming",
            transfer.FromName,
            transfer.ToEmail,
            transfer.PreviousOwnerRole,
            transfer.Note,
            transfer.Personal,
            transfer.CreatedAt,
            transfer.ExpiresAt,
            transfer.AcceptedAt,
            transfer.SwitchAt,
            transfer.SwitchedAt,
            transfer.EndedAt,
            transfer.HoldHours,
            transfer.Reschedules,
            transfer.RescheduleReason,
            transfer.NewName,
            transfer.FenceStart,
            transfer.LaggingRegions,
            transfer.CaughtUpAt);

    internal static ProjectAuthorityReply NotFound() =>
        ProjectRouter.Error(StatusCodes.Status404NotFound, "transfer_not_found", "Transfer not found.");

    internal static ProjectAuthorityReply Failed(TransferLookupOutcome outcome) => outcome switch
    {
        TransferNotFound => NotFound(),
        SystemStorageError s => ProjectRouter.Storage(s),
        ProjectTransfer => Changed(),
    };

    internal static ProjectAuthorityReply Failed(TransferWriteOutcome outcome) => outcome switch
    {
        TransferNotFound => NotFound(),
        TransferConflict c => ProjectRouter.Error(StatusCodes.Status409Conflict, c.Code, c.Message, retryable: true),
        SystemStorageError s => ProjectRouter.Storage(s),
        ProjectTransfer => Changed(),
    };

    private static ProjectAuthorityReply AdminOnly() =>
        ProjectRouter.Error(StatusCodes.Status403Forbidden, "admin_transfer", "TerraScale support started this transfer. To contest it, reply to the email about it or write to support@terrascale.tech.");

    private static ProjectAuthorityReply Changed() =>
        ProjectRouter.Error(StatusCodes.Status409Conflict, "transfer_changed", "The transfer changed while you were looking. Reload and try again.", retryable: true);

    [LoggerMessage(EventId = 8331, Level = LogLevel.Information, Message = "Transfer {TransferId} offered for project {ProjectId} ({Kind})")]
    private static partial void LogOffered(ILogger logger, string transferId, string projectId, string kind);
}
