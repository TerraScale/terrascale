using TerraScale.Endpoints;

namespace TerraScale.Dashboard.Pages.Shell.Endpoints;

public sealed class ShellVersionEndpoint : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/app/_/version");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        return ValueTask.FromResult(Results.NoContent());
    }
}
