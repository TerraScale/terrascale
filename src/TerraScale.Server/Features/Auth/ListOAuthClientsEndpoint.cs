using TerraScale.Endpoints;
using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Features.Projects;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class ListOAuthClientsEndpoint(RequestAuth auth, AuthStore authStore) : Endpoint<PageQuery, IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/oauth/clients");
        AuthenticateInHandler();
        Tags("OAuth");
        Summary("List OAuth clients");
        Description("Lists a project's OAuth clients with limit/cursor paging. Requires the user session of the project owner or an admin member; API keys are rejected.");
        Produces<OAuthClientListResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
    }

    public override async ValueTask<IResult> HandleAsync(PageQuery request, CancellationToken cancellationToken)
    {
        var projectId = AuthHttp.RouteValue(HttpContext, "projectId");
        var access = await OwnerSessionAccess.AuthorizeAsync(auth, HttpContext, projectId, ProjectRole.Admin, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            OwnerSessionGranted => CursorPagination.Parse(request) switch
            {
                PageRequest page => await ListAsync(projectId, page, cancellationToken),
                PageRequestInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
            },
        };
    }

    private async ValueTask<IResult> ListAsync(string projectId, PageRequest page, CancellationToken cancellationToken)
    {
        var listed = await authStore.ListOAuthClientsAsync(projectId, page, cancellationToken);
        return listed switch
        {
            OAuthClientPage clients => Results.Json(
                new OAuthClientListResponse(clients.Items, CursorPagination.NextCursor(page, clients.Items.Count, clients.Total)),
                ServerJson.Options),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
