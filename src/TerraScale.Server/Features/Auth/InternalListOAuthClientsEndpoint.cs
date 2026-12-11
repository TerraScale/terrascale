using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Projects;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class InternalListOAuthClientsEndpoint(InternalOAuthHelper helper, AuthStore authStore) : Endpoint<PageQuery, IResult>
{
    public override void Configure()
    {
        Get("/internal/projects/{projectId}/oauth/clients");
        AuthenticateInHandler();
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<OAuthClientListResponse>(StatusCodes.Status200OK);
    }

    public override ValueTask<IResult> HandleAsync(PageQuery request, CancellationToken cancellationToken) =>
        helper.WithProjectAsync(HttpContext, (projectId, token) => ListAsync(projectId, request, token), cancellationToken);

    private async ValueTask<IResult> ListAsync(string projectId, PageQuery request, CancellationToken cancellationToken) =>
        CursorPagination.Parse(request) switch
        {
            PageRequestInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
            PageRequest page => await authStore.ListOAuthClientsAsync(projectId, page, cancellationToken) switch
            {
                OAuthClientPage clients => Results.Json(
                    new OAuthClientListResponse(clients.Items, CursorPagination.NextCursor(page, clients.Items.Count, clients.Total)),
                    ServerJson.Options),
                SystemStorageError failure => InternalOAuthHelper.StorageError(failure),
            },
        };
}
