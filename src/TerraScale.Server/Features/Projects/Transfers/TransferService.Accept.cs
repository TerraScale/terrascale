using TerraScale.Engine;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Transfers;

public sealed partial class TransferService
{
    public async ValueTask<ProjectAuthorityReply> AcceptAsync(ProjectAuthorityCommand command, TransferAcceptPayload payload, CancellationToken cancellationToken)
    {
        var loaded = await LoadAsync(command.TransferId, cancellationToken);
        if (loaded is not ProjectTransfer transfer)
        {
            return Failed(loaded);
        }

        if (!IsRecipient(transfer, command.ActorEmail) || string.Equals(transfer.FromUserId, command.ActorUserId, StringComparison.Ordinal))
        {
            return NotFound();
        }

        if (transfer.State != TransferStates.Pending)
        {
            return transfer.IsOpen
                ? ProjectRouter.Error(StatusCodes.Status409Conflict, "transfer_already_accepted", "You already accepted this transfer.")
                : ProjectRouter.Error(StatusCodes.Status409Conflict, "transfer_closed", $"This transfer is already {transfer.State}.");
        }

        var receiver = await authStore.GetUserByIdAsync(command.ActorUserId, cancellationToken);
        if (receiver is not UserInfo { EmailVerified: true } accepting)
        {
            return receiver switch
            {
                UserInfo => ProjectRouter.Error(StatusCodes.Status403Forbidden, "email_unverified", "Verify your email address before accepting a project."),
                UserNotFound => ProjectRouter.Error(StatusCodes.Status401Unauthorized, "unauthorized", "Session user no longer exists."),
                SystemStorageError s => ProjectRouter.Storage(s),
            };
        }

        if (!IsRecipient(transfer, accepting.Email))
        {
            return NotFound();
        }

        var project = await systemStore.GetProjectFreshAsync(transfer.ProjectId, cancellationToken);
        if (project is not ProjectInfo current || !string.Equals(current.OwnerId, transfer.FromUserId, StringComparison.Ordinal))
        {
            return project switch
            {
                SystemStorageError s => ProjectRouter.Storage(s),
                ProjectInfo or SystemNotFound => ProjectRouter.Error(StatusCodes.Status409Conflict, "transfer_closed", "The project changed owner or was deleted. This transfer can no longer be accepted."),
            };
        }

        if (!string.Equals(payload.ConfirmName?.Trim(), current.Name, StringComparison.Ordinal))
        {
            return ProjectRouter.Error(StatusCodes.Status400BadRequest, "confirm_name_mismatch", $"Type the project name '{current.Name}' to accept.");
        }

        if (PreviousOwnerRoles.Parse(payload.PreviousOwnerRole ?? transfer.PreviousOwnerRole) is not { } role)
        {
            return ProjectRouter.Error(StatusCodes.Status400BadRequest, "validation_error", "previousOwnerRole must be leave, admin, member or viewer.");
        }

        var naming = await NewNameAsync(accepting.Id, current.Name, payload.NewName, cancellationToken);
        if (naming.Error is { } namingError)
        {
            return namingError;
        }

        var report = await fit.EvaluateAsync(current, accepting.Id, transfer, cancellationToken);
        if (report is not TransferFitReport fitted)
        {
            return report switch
            {
                SystemStorageError s => ProjectRouter.Storage(s),
                TransferFitReport => ProjectRouter.Storage(new SystemStorageError("The plan check gave no result.")),
            };
        }

        if (!fitted.Fits)
        {
            return ProjectRouter.Error(StatusCodes.Status409Conflict, "transfer_not_fit", fitted.Blockers[0].Message, new { fit = fitted });
        }

        if (await authority.AllNodesCapableAsync(client, cancellationToken) is { } notReady)
        {
            return ProjectRouter.Error(StatusCodes.Status409Conflict, notReady.Code, notReady.Message, retryable: true);
        }

        var hold = transfer.HoldHours == 0 ? await HoldHoursAsync(transfer.FromUserId, secondFactor: true, cancellationToken) : transfer.HoldHours;
        return await ScheduleAsync(transfer with { HoldHours = hold, AcceptedCosts = TransferFit.Costs(fitted) }, accepting, role, naming.Name, command, cancellationToken);
    }

    private readonly record struct NamingResult(string? Name, ProjectAuthorityReply? Error);

    private async ValueTask<NamingResult> NewNameAsync(string receiverId, string currentName, string? requested, CancellationToken cancellationToken)
    {
        var taken = await systemStore.OwnerHasProjectNamedAsync(receiverId, currentName, cancellationToken);
        if (taken is null)
        {
            return new NamingResult(null, ProjectRouter.Error(StatusCodes.Status503ServiceUnavailable, "storage_error", "Project names could not be checked. Retry in a few seconds.", retryable: true));
        }

        if (taken is false)
        {
            return new NamingResult(null, null);
        }

        var name = requested?.Trim();
        if (name is not { Length: > 0 } || !Identifiers.IsValidName(name))
        {
            return new NamingResult(null, ProjectRouter.Error(
                StatusCodes.Status409Conflict,
                "project_name_taken",
                $"You already have a project named '{currentName}'. Choose a new name for it (lowercase letters, digits and _; starts with a letter).",
                new { suggestedName = SuggestName(currentName) }));
        }

        var alsoTaken = await systemStore.OwnerHasProjectNamedAsync(receiverId, name, cancellationToken);
        return alsoTaken is false
            ? new NamingResult(name, null)
            : new NamingResult(null, ProjectRouter.Error(StatusCodes.Status409Conflict, "project_name_taken", $"You already have a project named '{name}'. Choose another name."));
    }

    public static string SuggestName(string name)
    {
        var stem = name.Length > 56 ? name[..56] : name;
        return $"{stem}_moved";
    }

    private async ValueTask<ProjectAuthorityReply> ScheduleAsync(
        ProjectTransfer transfer,
        UserInfo receiver,
        string role,
        string? newName,
        ProjectAuthorityCommand command,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var switchAt = now + timing.Delay(transfer.HoldHours);
        var accepted = await store.UpdateAsync(transfer, new Dictionary<string, object?>
        {
            ["state"] = TransferStates.Accepting,
            ["hold_hours"] = transfer.HoldHours,
            ["to_user"] = receiver.Id,
            ["accepted_at"] = TransferStore.Stamp(now),
            ["previous_owner_role"] = role,
            ["new_name"] = newName,
            ["accepted_costs"] = transfer.AcceptedCosts ?? string.Empty,
            ["switch_at"] = TransferStore.Stamp(switchAt),
            ["fence_start"] = TransferStore.Stamp(switchAt - timing.Lead),
        }, cancellationToken);
        if (accepted is not ProjectTransfer accepting)
        {
            return Failed(accepted);
        }

        await fence.ReloadAsync(cancellationToken);
        var acks = await FenceAcksAsync(accepting, cancellationToken);
        if (acks.CancelSaved)
        {
            await RevertAcceptAsync(accepting, cancellationToken);
            return await CancelSavedAsync(accepting.Id, cancellationToken) switch
            {
                { Status: < StatusCodes.Status300MultipleChoices } => ProjectRouter.Error(StatusCodes.Status409Conflict, "transfer_closed", "The sender cancelled this transfer."),
                { } failed => failed,
            };
        }

        if (acks.Missing is { Length: > 0 } missing)
        {
            await RevertAcceptAsync(accepting, cancellationToken);
            return ProjectRouter.Error(
                StatusCodes.Status503ServiceUnavailable,
                ProjectAuthority.NodesNotReadyCode,
                $"Not every server confirmed the transfer ({missing}). Nothing was changed; retry in a few seconds.",
                retryable: true);
        }

        var scheduled = await store.UpdateAsync(accepting, new Dictionary<string, object?> { ["state"] = TransferStates.Scheduled }, cancellationToken);
        if (scheduled is not ProjectTransfer ready)
        {
            await RevertAcceptAsync(accepting, cancellationToken);
            return Failed(scheduled);
        }

        await fence.ReloadAsync(cancellationToken);
        await audit.AcceptedAsync(ready, command, cancellationToken);
        await mail.ScheduledAsync(ready, cancellationToken);
        LogScheduled(logger, ready.Id, ready.ProjectId, ready.SwitchAt ?? now);
        return ProjectRouter.Ok(ToView(ready, receiver.Id, outgoing: false));
    }

    internal async ValueTask<FenceAcks> FenceAcksAsync(ProjectTransfer transfer, CancellationToken cancellationToken, bool confirm = false)
    {
        var missing = new List<string>();
        var cancelSaved = wishes.Has(transfer.Id);
        var peers = authority.Peers;
        var replies = await Task.WhenAll(peers.Select(async peer =>
            (peer.Node, Reply: await client.FenceAsync(peer, new FenceRequest(transfer.Id, transfer.Version, confirm), cancellationToken))));
        foreach (var (node, reply) in replies)
        {
            cancelSaved |= reply is { CancelSaved: true };
            var good = reply is { Holds: true, Capability: ProjectAuthorityCapability.Current } && (!confirm || reply.Fencing);
            if (!good)
            {
                missing.Add(node);
            }
        }

        return new FenceAcks(missing.Count == 0 ? null : string.Join(", ", missing), cancelSaved);
    }

    internal async ValueTask<ProjectAuthorityReply> CancelSavedAsync(string transferId, CancellationToken cancellationToken)
    {
        if (await LoadAsync(transferId, cancellationToken) is not ProjectTransfer transfer)
        {
            return ProjectRouter.Error(StatusCodes.Status404NotFound, "transfer_not_found", "Transfer not found.");
        }

        var command = new ProjectAuthorityCommand(ProjectAuthorityKinds.CancelTransfer, authority.AuthorityNodeName, transfer.FromUserId, string.Empty, transfer.ProjectId, transfer.Id);
        var reply = transfer.IsOpen
            ? await EndAsync(transfer, TransferStates.Cancelled, command, "saved_cancel", cancellationToken)
            : ProjectRouter.Ok(new TransferCancelled(transfer.State == TransferStates.Cancelled, transfer.Id, transfer.State));
        if (reply.Status < StatusCodes.Status300MultipleChoices)
        {
            wishes.Remove(transfer.Id);
        }

        return reply;
    }

    internal async ValueTask RevertAcceptAsync(ProjectTransfer accepting, CancellationToken cancellationToken)
    {
        var current = await store.GetAsync(accepting.Id, cancellationToken);
        if (current is ProjectTransfer { State: TransferStates.Accepting } stale)
        {
            await store.UpdateAsync(stale, new Dictionary<string, object?>
            {
                ["state"] = TransferStates.Pending,
                ["to_user"] = null,
                ["accepted_at"] = null,
                ["switch_at"] = null,
                ["fence_start"] = null,
                ["new_name"] = null,
                ["accepted_costs"] = null,
            }, CancellationToken.None);
            await fence.ReloadAsync(CancellationToken.None);
        }
    }

    [LoggerMessage(EventId = 8332, Level = LogLevel.Information, Message = "Transfer {TransferId} of project {ProjectId} scheduled to switch at {SwitchAt}")]
    private static partial void LogScheduled(ILogger logger, string transferId, string projectId, DateTimeOffset switchAt);
}
