using System.Reflection;
using TerraScale.Endpoints;

namespace TerraScale.Server.Features.Dashboard;

public sealed class LogoEndpoint : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/assets/{name}");
        AllowAnonymous();
        Tags("Dashboard");
        Produces(StatusCodes.Status200OK);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var name = HttpContext.Request.RouteValues["name"]?.ToString();
        var resourceName = name switch
        {
            "logo.svg" => "TerraScale.Server.Assets.logo-terrascale-white.svg",
            "icon.svg" => "TerraScale.Server.Assets.logo-icon-blue.svg",
            _ => null,
        };
        if (resourceName is null)
        {
            return ValueTask.FromResult(Results.NotFound());
        }
        var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            return ValueTask.FromResult(Results.NotFound());
        }
        return ValueTask.FromResult(Results.Stream(stream, "image/svg+xml"));
    }
}
