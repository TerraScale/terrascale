using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Features.Webhooks;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Transfers;

public readonly union TransferContentsOutcome(TransferContents, SystemStorageError);

public readonly union TransferReviewOutcome(TransferReview, SystemStorageError);

public sealed class TransferReviewBuilder(
    SystemStore systemStore,
    ProjectTeamStore team,
    BillingStore billing,
    WebhookStore webhooks,
    AuthStore authStore,
    TransferFit fit,
    PlatformProductAccess products)
{
    public async ValueTask<TransferReviewOutcome> BuildAsync(ProjectTransfer transfer, string receiverId, CancellationToken cancellationToken)
    {
        var project = await systemStore.GetProjectAsync(transfer.ProjectId, cancellationToken);
        if (project is not ProjectInfo found)
        {
            return project is SystemStorageError projectError ? projectError : new SystemStorageError("The project was deleted.");
        }

        var contents = await ContentsAsync(found, transfer.FromUserId, cancellationToken);
        if (contents is SystemStorageError contentsError)
        {
            return contentsError;
        }

        if (contents is not TransferContents summary)
        {
            return new SystemStorageError("Could not read the project contents.");
        }

        var report = await fit.EvaluateAsync(found, receiverId, transfer, cancellationToken);
        if (report is SystemStorageError fitError)
        {
            return fitError;
        }

        if (report is not TransferFitReport fitReport)
        {
            return new SystemStorageError("Could not check the plan limits.");
        }

        if (await systemStore.OwnerHasProjectNamedAsync(receiverId, found.Name, cancellationToken) is not bool nameTaken)
        {
            return new SystemStorageError("Could not check your project names.");
        }

        return new TransferReview(
            TransferService.ToView(transfer, receiverId, outgoing: false),
            summary,
            fitReport,
            nameTaken,
            nameTaken ? TransferService.SuggestName(found.Name) : null,
            transfer.HoldHours,
            transfer.IsFencing ? await DetailsAsync(found, cancellationToken) : null);
    }

    private async ValueTask<TransferDetails?> DetailsAsync(ProjectInfo project, CancellationToken cancellationToken)
    {
        var members = await team.ListMembersAsync(project, cancellationToken);
        var invites = await team.ListPendingInvitesAsync(project.Id, cancellationToken);
        var keys = await systemStore.ListApiKeysAsync(project.Id, cancellationToken);
        return (members, invites, keys) switch
        {
            (IReadOnlyList<ProjectMemberInfo> m, IReadOnlyList<ProjectInviteInfo> i, IReadOnlyList<ApiKeyInfo> k) => new TransferDetails(m, i, await products.ShownAsync(project.Id, k, cancellationToken)),
            (SystemStorageError, _, _) or (_, SystemStorageError, _) or (_, _, SystemStorageError) => null,
        };
    }

    private static int WebhookHosts(WebhookRecordsOutcome records) =>
        records is IReadOnlyList<WebhookRecord> list
            ? list.Select(static hook => Uri.TryCreate(hook.Url, UriKind.Absolute, out var uri) ? uri.IdnHost : hook.Url).Distinct(StringComparer.OrdinalIgnoreCase).Count()
            : 0;

    public async ValueTask<TransferContentsOutcome> ContentsAsync(ProjectInfo project, string senderId, CancellationToken cancellationToken)
    {
        var usage = await billing.GetProjectUsageAsync(project.Id, project.OwnerId, cancellationToken);
        if (usage is BillingStorageError usageError)
        {
            return new SystemStorageError(usageError.Message);
        }

        var members = await team.ListMembersAsync(project, cancellationToken);
        var invites = await team.ListPendingInvitesAsync(project.Id, cancellationToken);
        var senderEmail = await authStore.GetUserByIdAsync(senderId, cancellationToken) is UserInfo sender ? sender.Email : null;
        var senderInvites = await team.ListPendingInvitesCreatedByAsync(project.Id, senderId, senderEmail, cancellationToken);
        var senderKeys = await systemStore.ListApiKeysCreatedByAsync(project.Id, senderId, cancellationToken);
        var hooks = await webhooks.CountWebhooksAsync(project.Id, cancellationToken);
        var hookRecords = await webhooks.GetProjectWebhooksAsync(project.Id, cancellationToken);
        var clients = await authStore.ListOAuthClientsAsync(project.Id, new PageRequest(CursorPagination.MaxLimit, 0), cancellationToken);
        var apps = await fit.HostedAppNamesAsync(project.Id, cancellationToken);
        var tenants = await systemStore.CountTenantsAsync(project.Id, cancellationToken);
        var domainCount = await fit.CustomDomainCountAsync(project.Id, cancellationToken);
        var signInClients = apps is IReadOnlyList<string> appNames ? await fit.SignInClientCountAsync(project.Id, appNames, cancellationToken) : 0;
        var containerUse = fit.ContainerUse(project.Id);
        if (tenants is null || domainCount is null || signInClients is null)
        {
            return new SystemStorageError("Could not count the project's tenants, domains and sign-in clients.");
        }

        if (containerUse is SystemStorageError containerFailure)
        {
            return containerFailure;
        }

        if (hooks is WebhookStorageFailure hookFailure)
        {
            return new SystemStorageError(hookFailure.Message);
        }

        if (hookRecords is WebhookStorageFailure hookListFailure)
        {
            return new SystemStorageError(hookListFailure.Message);
        }

        var failure = members switch { SystemStorageError s => s, IReadOnlyList<ProjectMemberInfo> => (SystemStorageError?)null }
            ?? invites switch { SystemStorageError s => s, IReadOnlyList<ProjectInviteInfo> => (SystemStorageError?)null }
            ?? senderInvites switch { SystemStorageError s => s, IReadOnlyList<ProjectInviteInfo> => (SystemStorageError?)null }
            ?? senderKeys switch { SystemStorageError s => s, IReadOnlyList<ApiKeyInfo> => (SystemStorageError?)null }
            ?? clients switch { SystemStorageError s => s, ItemPage<OAuthClientInfo> => (SystemStorageError?)null }
            ?? apps switch { SystemStorageError s => s, IReadOnlyList<string> => (SystemStorageError?)null };
        if (failure is { } stop)
        {
            return stop;
        }

        if (usage is not ProjectUsageResponse projectUsage)
        {
            return new SystemStorageError("The transfer check gave no result.");
        }

        var memberList = members is IReadOnlyList<ProjectMemberInfo> m ? m : [];
        var inviteList = invites is IReadOnlyList<ProjectInviteInfo> i ? i : [];
        return new TransferContents(
            projectUsage.DatabasesCount,
            (int)tenants.Value,
            projectUsage.BucketsCount,
            apps is IReadOnlyList<string> a ? a.Count : 0,
            domainCount.Value,
            memberList.Count(member => !string.Equals(member.UserId, project.OwnerId, StringComparison.Ordinal)),
            inviteList.Count,
            senderInvites is IReadOnlyList<ProjectInviteInfo> fromSender ? fromSender.Count : 0,
            projectUsage.ApiKeysCount,
            senderKeys is IReadOnlyList<ApiKeyInfo> k ? k.Count : 0,
            hooks is long hookCount ? (int)hookCount : 0,
            WebhookHosts(hookRecords),
            clients is ItemPage<OAuthClientInfo> page ? page.Items.Count : 0,
            signInClients.Value,
            projectUsage.StorageBytes,
            containerUse is ProjectContainerUse { Containers: true },
            containerUse is ProjectContainerUse { Registry: true });
    }
}
