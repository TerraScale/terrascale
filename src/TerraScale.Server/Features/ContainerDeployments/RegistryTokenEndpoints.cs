using TerraScale.Endpoints;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Projects;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.ContainerDeployments;

public sealed record CreateRegistryTokenRequest(string Label, string Scope, int? ExpiresInDays = null);

public sealed record RegistryTokenListResponse(IReadOnlyList<RegistryTokenSummary> Tokens);

public sealed record RevokeRegistryTokenResponse(string Id, bool Revoked);

public sealed class ListRegistryTokensEndpoint(
    RequestAuth auth,
    SystemStore systemStore,
    RegistryTokenStore tokens,
    ContainerReleases? containers = null) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/containers/{service}/registry/tokens");
        AuthenticateInHandler();
        Tags(ContainerEndpointSupport.Tag);
        Summary("List registry tokens");
        Description("Lists scoped registry push/pull tokens for an approved service. Secrets are never returned after creation. Requires the project owner's user session.");
        Produces<RegistryTokenListResponse>(StatusCodes.Status200OK);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        ContainerEndpointSupport.AuthorizedAsync(HttpContext, auth, systemStore, containers, async (service, projectId) =>
        {
            var name = DatabaseAccess.RouteValue(HttpContext, "service");
            return service.Resolve(projectId, name) switch
            {
                AllowedContainer => await tokens.ListAsync(projectId, name, cancellationToken) switch
                {
                    IReadOnlyList<RegistryTokenSummary> list => Results.Json(new RegistryTokenListResponse(list), ServerJson.Options),
                    ContainerError error => ContainerEndpointSupport.Error(error),
                },
                ContainerError error => ContainerEndpointSupport.Error(error),
            };
        }, cancellationToken);
}

public sealed class CreateRegistryTokenEndpoint(
    RequestAuth auth,
    SystemStore systemStore,
    RegistryTokenStore tokens,
    ContainerReleases? containers = null) : Endpoint<CreateRegistryTokenRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/containers/{service}/registry/tokens");
        AuthenticateInHandler();
        Tags(ContainerEndpointSupport.Tag);
        Summary("Create a scoped registry token");
        Description("Creates a revocable pull or push token scoped strictly to one project container service. The raw secret is returned once. Requires the project owner's user session.");
        Produces<RegistryTokenIssued>(StatusCodes.Status201Created);
    }

    public override ValueTask<IResult> HandleAsync(CreateRegistryTokenRequest request, CancellationToken cancellationToken) =>
        ContainerEndpointSupport.AuthorizedAsync(HttpContext, auth, systemStore, containers, async (service, projectId) =>
        {
            var name = DatabaseAccess.RouteValue(HttpContext, "service");
            var owner = await auth.ResolveCallerAsync(HttpContext, cancellationToken) is AuthenticatedUser user ? user.UserId : projectId;
            return service.Resolve(projectId, name) switch
            {
                AllowedContainer => await tokens.CreateAsync(projectId, name, request.Label, request.Scope, owner, request.ExpiresInDays, cancellationToken) switch
                {
                    RegistryTokenIssued issued => Results.Json(issued, ServerJson.Options, statusCode: StatusCodes.Status201Created),
                    ContainerError error => ContainerEndpointSupport.Error(error),
                },
                ContainerError error => ContainerEndpointSupport.Error(error),
            };
        }, cancellationToken);
}

public sealed class RevokeRegistryTokenEndpoint(
    RequestAuth auth,
    SystemStore systemStore,
    RegistryTokenStore tokens,
    ContainerReleases? containers = null) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/containers/{service}/registry/tokens/{tokenId}");
        AuthenticateInHandler();
        Tags(ContainerEndpointSupport.Tag);
        Summary("Revoke a registry token");
        Description("Immediately revokes a scoped registry token. Requires the project owner's user session.");
        Produces<RevokeRegistryTokenResponse>(StatusCodes.Status200OK);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        ContainerEndpointSupport.AuthorizedAsync(HttpContext, auth, systemStore, containers, async (service, projectId) =>
        {
            var name = DatabaseAccess.RouteValue(HttpContext, "service");
            var tokenId = DatabaseAccess.RouteValue(HttpContext, "tokenId");
            return service.Resolve(projectId, name) switch
            {
                AllowedContainer => await tokens.RevokeAsync(projectId, name, tokenId, cancellationToken) switch
                {
                    true => Results.Json(new RevokeRegistryTokenResponse(tokenId, true), ServerJson.Options),
                    false => ContainerEndpointSupport.Error(new ContainerError(StatusCodes.Status404NotFound, "token_not_found", "Registry token not found.")),
                    ContainerError error => ContainerEndpointSupport.Error(error),
                },
                ContainerError error => ContainerEndpointSupport.Error(error),
            };
        }, cancellationToken);
}
