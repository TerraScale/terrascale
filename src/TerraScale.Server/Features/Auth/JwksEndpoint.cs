using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class JwksEndpoint(OidcKeyService keys) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/.well-known/jwks.json");
        AllowAnonymous();
        Tags("OAuth");
        Summary("Get JSON Web Key Set");
        Description("Publishes the public keys that verify TerraScale-issued OIDC ID tokens. No authentication.");
        Produces<JwksResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "public, max-age=300";
        return Results.Json(await keys.GetJwksAsync(cancellationToken), ServerJson.Options);
    }
}
