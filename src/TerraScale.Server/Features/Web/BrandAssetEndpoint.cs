using System.Reflection;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Web.WebShared;

namespace TerraScale.Server.Features.Web;

public sealed class BrandAssetEndpoint : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/assets/{name}");
        AllowAnonymous();
        Tags("Web");
        Produces(StatusCodes.Status200OK);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var resourceName = WebSession.RouteValue(HttpContext, "name") switch
        {
            "logo.svg" or "logo-terrascale-white.svg" => "TerraScale.Server.Assets.logo-terrascale-white.svg",
            "icon.svg" or "logo-icon-blue.svg" => "TerraScale.Server.Assets.logo-icon-blue.svg",
            _ => string.Empty,
        };
        if (resourceName.Length == 0
            || Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName) is not { } stream)
        {
            return ValueTask.FromResult(Results.NotFound());
        }

        HttpContext.Response.Headers.CacheControl = "public, max-age=86400";
        return ValueTask.FromResult(Results.Stream(stream, "image/svg+xml"));
    }
}
