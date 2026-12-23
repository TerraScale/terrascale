using TerraScale.Dashboard.Pages.Shell.ViewModels;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;

namespace TerraScale.Dashboard.Pages.Shell.Endpoints;

public sealed class PaletteEndpoint(DashboardTabScopes scopes) : EndpointWithoutRequest<IResult>
{
    public const string Path = "/app/_/palette";

    public override void Configure()
    {
        Get(Path);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        return await scopes.ResolveAsync(HttpContext, DashboardTabs.DatabasesKey, cancellationToken) switch
        {
            DashboardTabScope { ProjectId: { Length: > 0 } projectId } scope =>
                Results.Json(await PaletteViewModel.LoadAsync(scope.Client, projectId, cancellationToken), DashboardJson.Options),
            DashboardTabScope => Results.Json(Array.Empty<Models.PaletteResource>(), DashboardJson.Options),
            DashboardProjectUnavailable => Results.StatusCode(StatusCodes.Status404NotFound),
            DashboardAnonymous => Results.StatusCode(StatusCodes.Status401Unauthorized),
            DashboardUnavailable => Results.StatusCode(StatusCodes.Status503ServiceUnavailable),
            DashboardUnknownTab => Results.StatusCode(StatusCodes.Status404NotFound),
        };
    }
}
