using Microsoft.Net.Http.Headers;
using TerraScale.Dashboard.Pages.Explorer.Models;
using TerraScale.Dashboard.Pages.Explorer.ViewModels;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;

namespace TerraScale.Dashboard.Pages.Explorer.Endpoints;

public sealed class ExplorerExportEndpoint(DashboardTabScopes scopes) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(ExplorerRoutes.ExportRoute);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        var state = ExplorerState.From(WorkspaceView.FromRequest(HttpContext, ExplorerRoutes.Key));
        return await scopes.ResolveAsync(HttpContext, ExplorerRoutes.Key, cancellationToken) switch
        {
            DashboardTabScope scope => await ExportAsync(scope, state, cancellationToken),
            DashboardProjectUnavailable => Results.NotFound(),
            DashboardAnonymous => Results.Redirect(DashboardUrls.LoginFor(DashboardTabs.PageUrl(ExplorerRoutes.Key, DashboardTabScopes.ProjectIdOf(HttpContext)))),
            DashboardUnavailable unavailable => Problem(DashboardErrorMapper.Map(unavailable.Failure)),
            DashboardUnknownTab unknown => Results.Problem($"'{unknown.Key}' is not a console view.", statusCode: StatusCodes.Status404NotFound),
        };
    }

    private async ValueTask<IResult> ExportAsync(DashboardTabScope scope, ExplorerState state, CancellationToken cancellationToken)
    {
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            return Results.Problem("Select or create a project first.", statusCode: StatusCodes.Status400BadRequest);
        }

        return await ExplorerWrites.ExportAsync(
            scope.Client,
            projectId,
            state,
            ExplorerRoutes.ExportRequestOf(
                DashboardUrls.Query(HttpContext, ExplorerRoutes.FormatQuery),
                DashboardUrls.Query(HttpContext, ExplorerRoutes.ExportLimitQuery)),
            cancellationToken) switch
        {
            ExplorerExportReady ready => Stream(ready.Download),
            ExplorerExportInvalid invalid => Results.Problem(invalid.Message, statusCode: StatusCodes.Status400BadRequest),
            ExplorerExportFailed failed => Problem(failed.Error),
        };
    }

    private IResult Stream(DownloadedExport download)
    {
        HttpContext.Response.RegisterForDisposeAsync(download);
        HttpContext.Response.Headers[HeaderNames.XContentTypeOptions] = "nosniff";
        var extension = download.Format == CollectionExportFormat.Json ? "json" : "ndjson";
        return Results.Stream(
            body => download.Content.CopyToAsync(body, HttpContext.RequestAborted),
            download.ContentType,
            download.FileName ?? $"{download.Collection}.{extension}");
    }

    private static IResult Problem(DashboardError error) => Results.Problem(error.Message, statusCode: error.StatusCode);
}
