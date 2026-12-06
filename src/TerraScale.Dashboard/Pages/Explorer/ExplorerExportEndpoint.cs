using Microsoft.Net.Http.Headers;
using TerraScale.Dashboard.Pages.Projects;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;

namespace TerraScale.Dashboard.Pages.Explorer;

public sealed class ExplorerExportEndpoint(DashboardTabScopes scopes) : EndpointWithoutRequest<IResult>
{
    public const string FormatQuery = "format";

    public override void Configure()
    {
        Get(ExplorerView.ExportRoute);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        var state = ExplorerState.From(WorkspaceView.FromRequest(HttpContext, ExplorerView.Key));
        return await scopes.ResolveAsync(HttpContext, ExplorerView.Key, cancellationToken) switch
        {
            DashboardTabScope scope => await ExportAsync(scope, state, cancellationToken),
            DashboardAnonymous => Results.Redirect(DashboardUrls.LoginFor(DashboardTabs.PageUrl(ExplorerView.Key, DashboardTabScopes.ProjectIdOf(HttpContext)))),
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

        if (state.Database.Length == 0 || state.Collection.Length == 0)
        {
            return Results.Problem("Choose a database and collection to export.", statusCode: StatusCodes.Status400BadRequest);
        }

        var collection = scope.Client.Database(projectId, state.Database).Collection(state.Collection);
        var definition = state.FilterField.Length == 0
            ? null
            : await collection.GetDefinitionAsync(cancellationToken) switch
            {
                CollectionDefinition found => found,
                ApiFailure => null,
            };
        var options = new CollectionExportOptions
        {
            Format = ExplorerView.ExportFormatOf(DashboardUrls.Query(HttpContext, FormatQuery)),
            Where = ExplorerView.FilterOf(state, definition),
            Sort = [state.Sort.StartsWith('-') ? new SortSpec(state.Sort[1..], SortDirection.Desc) : new SortSpec(state.Sort)],
        };
        return await collection.ExportStreamAsync(options, cancellationToken) switch
        {
            DownloadedExport download => Stream(download),
            ApiFailure failure => Problem(DashboardErrorMapper.Map(failure)),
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
