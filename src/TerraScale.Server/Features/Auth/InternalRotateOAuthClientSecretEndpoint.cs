using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class InternalRotateOAuthClientSecretEndpoint(InternalOAuthHelper helper, AuthStore authStore, AuditStore audit)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post("/internal/projects/{projectId}/oauth/clients/{clientId}/rotate-secret");
        AuthenticateInHandler();
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<CreatedOAuthClientResponse>(StatusCodes.Status200OK);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        helper.WithProjectAsync(HttpContext, RotateAsync, cancellationToken);

    private async ValueTask<IResult> RotateAsync(string projectId, CancellationToken cancellationToken)
    {
        var author = InternalOAuthHelper.Operator(HttpContext);
        var clientId = AuthHttp.RouteValue(HttpContext, "clientId");
        var rotated = await authStore.RotateOAuthClientSecretAsync(projectId, clientId, author, cancellationToken);
        return rotated switch
        {
            CreatedOAuthClientResponse response => await audit.RecordedOperatorAsync(
                HttpContext,
                Results.Json(response, ServerJson.Options),
                projectId,
                AuditActions.OAuthClientSecretRotated,
                AuditTargets.OAuthClient,
                response.Client.ClientId,
                author.Actor),
            OAuthClientNotFound missing => InternalOAuthHelper.ClientNotFound(missing),
            OAuthClientIsPublic client => RequestAuth.ErrorResult(
                StatusCodes.Status400BadRequest,
                "public_client",
                $"OAuth client '{client.ClientId}' is public and has no secret to rotate."),
            SystemStorageError failure => InternalOAuthHelper.StorageError(failure),
        };
    }
}
