using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class CreateOAuthClientEndpoint(RequestAuth auth, AuthStore authStore) : Endpoint<CreateOAuthClientRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/oauth/clients");
        AuthenticateInHandler();
        Tags("OAuth");
        Produces<CreatedOAuthClientResponse>(StatusCodes.Status201Created);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
    }

    public override async ValueTask<IResult> HandleAsync(CreateOAuthClientRequest request, CancellationToken cancellationToken)
    {
        var projectId = AuthHttp.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess => await CreateAsync(projectId, request, cancellationToken),
        };
    }

    private async ValueTask<IResult> CreateAsync(string projectId, CreateOAuthClientRequest request, CancellationToken cancellationToken)
    {
        var created = await authStore.CreateOAuthClientAsync(projectId, request, cancellationToken);
        return created switch
        {
            CreatedOAuthClientResponse response =>
                Results.Json(response, AuthJsonContext.Default.CreatedOAuthClientResponse, statusCode: StatusCodes.Status201Created),
            SystemValidation v => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", v.Message),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
