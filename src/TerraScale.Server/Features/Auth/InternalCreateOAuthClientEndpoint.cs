using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class InternalCreateOAuthClientEndpoint(InternalOAuthHelper helper, AuthStore authStore, AuditStore audit)
    : Endpoint<CreateOAuthClientRequest, IResult>
{
    public override void Configure()
    {
        Post("/internal/projects/{projectId}/oauth/clients");
        AuthenticateInHandler();
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<CreatedOAuthClientResponse>(StatusCodes.Status201Created);
    }

    public override ValueTask<IResult> HandleAsync(CreateOAuthClientRequest request, CancellationToken cancellationToken) =>
        helper.WithProjectAsync(HttpContext, (projectId, token) => CreateAsync(projectId, request, token), cancellationToken);

    private async ValueTask<IResult> CreateAsync(string projectId, CreateOAuthClientRequest request, CancellationToken cancellationToken)
    {
        var author = InternalOAuthHelper.Operator(HttpContext);
        var created = await authStore.CreateOAuthClientAsync(projectId, request, author, cancellationToken);
        return created switch
        {
            CreatedOAuthClientResponse response => await audit.RecordedOperatorAsync(
                HttpContext,
                Results.Json(response, ServerJson.Options, statusCode: StatusCodes.Status201Created),
                projectId,
                AuditActions.OAuthClientCreated,
                AuditTargets.OAuthClient,
                response.Client.ClientId,
                author.Actor),
            SystemValidation invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
            SystemStorageError failure => InternalOAuthHelper.StorageError(failure),
        };
    }
}
