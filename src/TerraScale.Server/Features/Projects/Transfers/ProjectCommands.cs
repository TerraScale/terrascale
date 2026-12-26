using System.Text.Json;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Infrastructure;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Features.Projects.Transfers;

public sealed record ProjectCreatePayload(string Name, bool FirstRun);

public sealed record ProjectRenamePayload(string Name);

public sealed class ProjectCommands(
    SystemStore systemStore,
    BillingStore billing,
    TransferStore store,
    TransferService transfers,
    OwnershipFence fence,
    TransferGate gate)
{
    public async ValueTask<ProjectAuthorityReply> ExecuteAsync(ProjectAuthorityCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Kind == ProjectAuthorityKinds.CreateProject)
        {
            return await DispatchAsync(command, cancellationToken);
        }

        using var lease = await gate.EnterAsync(cancellationToken);
        return await DispatchAsync(command, cancellationToken);
    }

    private async ValueTask<ProjectAuthorityReply> DispatchAsync(ProjectAuthorityCommand command, CancellationToken cancellationToken)
    {
        return command.Kind switch
        {
            ProjectAuthorityKinds.CreateProject => Parse<ProjectCreatePayload>(command) is { } create
                ? await CreateAsync(command, create, cancellationToken)
                : Invalid(command),
            ProjectAuthorityKinds.RenameProject => Parse<ProjectRenamePayload>(command) is { } rename
                ? await RenameAsync(command, rename, cancellationToken)
                : Invalid(command),
            ProjectAuthorityKinds.DeleteProject => await DeleteAsync(command, cancellationToken),
            ProjectAuthorityKinds.CreateTransfer => Parse<TransferCreatePayload>(command) is { } offer
                ? await transfers.CreateAsync(command, offer, asAdmin: false, cancellationToken)
                : Invalid(command),
            ProjectAuthorityKinds.AdminTransfer => await PlatformOwnerRefusalAsync(command, cancellationToken) is { } adminRefused
                ? adminRefused
                : Parse<TransferCreatePayload>(command) is { } adminOffer
                    ? await transfers.CreateAsync(command, adminOffer, asAdmin: true, cancellationToken)
                    : Invalid(command),
            ProjectAuthorityKinds.AdminCancelTransfer => await PlatformOwnerRefusalAsync(command, cancellationToken) is { } cancelRefused
                ? cancelRefused
                : await transfers.CancelAsync(command, asAdmin: true, cancellationToken),
            ProjectAuthorityKinds.AcceptTransfer => Parse<TransferAcceptPayload>(command) is { } accept
                ? await transfers.AcceptAsync(command, accept, cancellationToken)
                : Invalid(command),
            ProjectAuthorityKinds.DeclineTransfer => await transfers.DeclineAsync(command, cancellationToken),
            ProjectAuthorityKinds.CancelTransfer => await transfers.CancelAsync(command, asAdmin: false, cancellationToken),
            ProjectAuthorityKinds.CancelByToken => Parse<TransferTokenPayload>(command) is { } cancelToken
                ? await transfers.CancelByTokenAsync(command, cancelToken, cancellationToken)
                : Invalid(command),
            ProjectAuthorityKinds.BlockByToken => Parse<TransferTokenPayload>(command) is { } blockToken
                ? await transfers.BlockByTokenAsync(command, blockToken, cancellationToken)
                : Invalid(command),
            ProjectAuthorityKinds.UnblockEmail => await transfers.UnblockAsync(command, cancellationToken),
            ProjectAuthorityKinds.CloseAccount => Parse<AccountClosePayload>(command) is { } close
                ? await transfers.CloseAccountAsync(command, close, cancellationToken)
                : Invalid(command),
            { } unknown => ProjectRouter.Error(StatusCodes.Status400BadRequest, "unknown_command", $"Unknown project command '{unknown}'."),
        };
    }

    private async ValueTask<ProjectAuthorityReply> CreateAsync(ProjectAuthorityCommand command, ProjectCreatePayload payload, CancellationToken cancellationToken)
    {
        var ownerId = command.ActorUserId;
        using var gate = await billing.AcquireOwnerQuotaGateAsync(ownerId, cancellationToken);
        var personal = await billing.PersonalProjectAsync(ownerId, cancellationToken);
        return personal switch
        {
            string when payload.FirstRun => ProjectRouter.Error(StatusCodes.Status409Conflict, FirstRunContract.ProjectExistsCode, "Your Personal Project already exists."),
            string or BillingNotFound => await billing.CheckProjectQuotaAsync(ownerId, cancellationToken) switch
            {
                QuotaAvailable => Created(await systemStore.CreateProjectAsync(ownerId, payload.Name, personal is BillingNotFound, cancellationToken)),
                PlanLimitExceeded exceeded => ProjectRouter.Error(
                    StatusCodes.Status402PaymentRequired,
                    PlanQuotaHttp.LimitError(exceeded).Code,
                    PlanQuotaHttp.LimitError(exceeded).Message,
                    new { resource = exceeded.Resource, plan = exceeded.PlanSlug, limit = exceeded.Limit, used = exceeded.Used }),
                BillingStorageError error => ProjectRouter.Storage(new SystemStorageError(error.Message)),
            },
            BillingStorageError error => ProjectRouter.Storage(new SystemStorageError(error.Message)),
        };
    }

    private static ProjectAuthorityReply Created(ProjectCreateOutcome outcome) => outcome switch
    {
        ProjectInfo project => ProjectRouter.Ok(project, StatusCodes.Status201Created),
        SystemConflict c => ProjectRouter.Error(StatusCodes.Status409Conflict, "conflict", c.Message),
        SystemValidation v => ProjectRouter.Error(StatusCodes.Status400BadRequest, "validation_error", v.Message),
        SystemStorageError s => ProjectRouter.Storage(s),
    };

    private async ValueTask<ProjectAuthorityReply> RenameAsync(ProjectAuthorityCommand command, ProjectRenamePayload payload, CancellationToken cancellationToken)
    {
        if (await OwnerRefusalAsync(command, cancellationToken) is { } refused)
        {
            return refused;
        }

        return await systemStore.RenameProjectAsync(command.ProjectId!, payload.Name, cancellationToken) switch
        {
            ProjectInfo project => ProjectRouter.Ok(project),
            SystemNotFound nf => ProjectRouter.Error(StatusCodes.Status404NotFound, "project_not_found", nf.Message),
            SystemConflict c when PlatformIdentity.IsPlatformProject(command.ProjectId!) => ProjectRouter.Error(StatusCodes.Status409Conflict, "platform_project_protected", c.Message),
            SystemConflict c => ProjectRouter.Error(StatusCodes.Status409Conflict, "conflict", c.Message),
            SystemValidation v => ProjectRouter.Error(StatusCodes.Status400BadRequest, "validation_error", v.Message),
            SystemStorageError s => ProjectRouter.Storage(s),
        };
    }

    private async ValueTask<ProjectAuthorityReply> DeleteAsync(ProjectAuthorityCommand command, CancellationToken cancellationToken)
    {
        if (await OwnerRefusalAsync(command, cancellationToken) is { } refused)
        {
            return refused;
        }

        var projectId = command.ProjectId!;
        var deleted = await systemStore.BeginProjectDeletionAsync(projectId, cancellationToken);
        if (deleted is bool)
        {
            await transfers.CancelOpenForDeletedProjectAsync(projectId, command, cancellationToken);
        }

        return deleted switch
        {
            bool => ProjectRouter.Ok(new DeletedResponse(projectId)),
            SystemNotFound nf => ProjectRouter.Error(StatusCodes.Status404NotFound, "project_not_found", nf.Message),
            SystemConflict c => ProjectRouter.Error(StatusCodes.Status409Conflict, "platform_project_protected", c.Message),
            SystemBusy busy => ProjectRouter.Error(StatusCodes.Status409Conflict, "database_busy", busy.Message),
            SystemStorageError s => ProjectRouter.Storage(s),
        };
    }

    private async ValueTask<ProjectAuthorityReply?> PlatformOwnerRefusalAsync(ProjectAuthorityCommand command, CancellationToken cancellationToken) =>
        await systemStore.GetProjectFreshAsync(PlatformIdentity.ProjectId, cancellationToken) switch
        {
            ProjectInfo platform when string.Equals(platform.OwnerId, command.ActorUserId, StringComparison.Ordinal) => null,
            ProjectInfo => ProjectRouter.Error(StatusCodes.Status403Forbidden, "platform_owner_only", "Only the verified platform owner can do this."),
            SystemNotFound => ProjectRouter.Error(StatusCodes.Status403Forbidden, "platform_owner_only", "Only the verified platform owner can do this."),
            SystemStorageError s => ProjectRouter.Storage(s),
        };

    private async ValueTask<ProjectAuthorityReply?> OwnerRefusalAsync(ProjectAuthorityCommand command, CancellationToken cancellationToken)
    {
        if (command.ProjectId is not { Length: > 0 } projectId)
        {
            return ProjectRouter.Error(StatusCodes.Status400BadRequest, "validation_error", "projectId is required.");
        }

        var project = await systemStore.GetProjectFreshAsync(projectId, cancellationToken);
        switch (project)
        {
            case ProjectInfo found when !string.Equals(found.OwnerId, command.ActorUserId, StringComparison.Ordinal):
                return ProjectRouter.Error(StatusCodes.Status403Forbidden, "forbidden", "Only the project owner can do this.");
            case ProjectInfo:
                break;
            case SystemNotFound nf:
                return ProjectRouter.Error(StatusCodes.Status404NotFound, "project_not_found", nf.Message);
            case SystemStorageError s:
                return ProjectRouter.Storage(s);
        }

        if (fence.Active(projectId) is { } active)
        {
            return active.SupportHold ? SupportHold() : Switching();
        }

        return await store.ListOpenForProjectAsync(projectId, cancellationToken) switch
        {
            IReadOnlyList<ProjectTransfer> open when open.Any(static transfer => transfer.Kind == TransferKinds.Admin) => SupportHold(),
            IReadOnlyList<ProjectTransfer> open when open.Any(static transfer => transfer.IsFencing) => Switching(),
            IReadOnlyList<ProjectTransfer> => null,
            SystemStorageError s => ProjectRouter.Storage(s),
        };
    }

    private static ProjectAuthorityReply SupportHold() =>
        ProjectRouter.Error(StatusCodes.Status409Conflict, OwnershipFence.SwitchingCode, OwnershipFence.SupportHoldMessage);

    private static ProjectAuthorityReply Switching() =>
        ProjectRouter.Error(
            StatusCodes.Status409Conflict,
            OwnershipFence.SwitchingCode,
            "This project is moving to a new owner. Its name and settings cannot change until the switch is done or the transfer is cancelled.");

    internal static T? Parse<T>(ProjectAuthorityCommand command)
        where T : class
    {
        if (command.Payload is not { ValueKind: JsonValueKind.Object } payload)
        {
            return null;
        }

        try
        {
            return payload.Deserialize<T>(ServerJson.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ProjectAuthorityReply Invalid(ProjectAuthorityCommand command) =>
        ProjectRouter.Error(StatusCodes.Status400BadRequest, "validation_error", $"The {command.Kind} request body is not valid.");
}
