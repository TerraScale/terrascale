using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class InternalDeleteOAuthClientEndpoint(InternalOAuthHelper helper, AuthStore authStore, AuditStore audit)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/internal/projects/{projectId}/oauth/clients/{clientId}");
        AuthenticateInHandler();
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        helper.WithProjectAsync(HttpContext, DeleteAsync, cancellationToken);

    private async ValueTask<IResult> DeleteAsync(string projectId, CancellationToken cancellationToken)
    {
        var clientId = AuthHttp.RouteValue(HttpContext, "clientId");
        var deleted = await authStore.DeleteOAuthClientAsync(projectId, clientId, cancellationToken);
        return deleted switch
        {
            OAuthClientDeleted removed => await audit.RecordedOperatorAsync(
                HttpContext,
                Results.Json(new { Deleted = true, removed.ClientId, ProjectId = projectId }, ServerJson.Options),
                projectId,
                AuditActions.OAuthClientDeleted,
                AuditTargets.OAuthClient,
                removed.ClientId,
                InternalOAuthHelper.Operator(HttpContext).Actor),
            OAuthClientNotFound missing => InternalOAuthHelper.ClientNotFound(missing),
            SystemStorageError failure => InternalOAuthHelper.StorageError(failure),
        };
    }
}
