using System.Globalization;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Features.Projects;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class UpdateOAuthClientEndpoint(RequestAuth auth, AuthStore authStore, AuditStore audit) : Endpoint<UpdateOAuthClientRequest, IResult>
{
    public override void Configure()
    {
        Patch("/projects/{projectId}/oauth/clients/{clientId}");
        AuthenticateInHandler();
        Tags("OAuth");
        Summary("Update OAuth client");
        Description("Updates a project's OAuth client name or redirect URIs. Requires the user session of the project owner or an admin member; API keys are rejected.");
        Produces<OAuthClientInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(UpdateOAuthClientRequest request, CancellationToken cancellationToken)
    {
        var projectId = AuthHttp.RouteValue(HttpContext, "projectId");
        var clientId = AuthHttp.RouteValue(HttpContext, "clientId");
        var access = await OwnerSessionAccess.AuthorizeAsync(auth, HttpContext, projectId, ProjectRole.Admin, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            OwnerSessionGranted => await UpdateAsync(projectId, clientId, request, cancellationToken),
        };
    }

    private async ValueTask<IResult> UpdateAsync(string projectId, string clientId, UpdateOAuthClientRequest request, CancellationToken cancellationToken)
    {
        var updated = await authStore.UpdateOAuthClientAsync(projectId, clientId, request, cancellationToken);
        return updated switch
        {
            OAuthClientInfo client => await audit.RecordedAsync(
                HttpContext,
                Results.Json(client, ServerJson.Options),
                projectId,
                AuditActions.OAuthClientUpdated,
                AuditTargets.OAuthClient,
                client.ClientId,
                AuditStore.Details(
                    ("name", request.Name is null ? null : client.Name),
                    ("redirect_uris", request.RedirectUris is null ? null : client.RedirectUris.Count.ToString(CultureInfo.InvariantCulture)))),
            OAuthClientNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "oauth_client_not_found", $"OAuth client '{nf.ClientId}' not found."),
            SystemValidation v => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", v.Message),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
