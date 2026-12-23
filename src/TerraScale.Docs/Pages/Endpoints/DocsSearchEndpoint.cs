using TerraScale.Docs.Pages.ViewModels;
using TerraScale.Docs.Pages.Views;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;
using TerraScale.Ui.Runtime;

namespace TerraScale.Docs.Pages.Endpoints;

public sealed class DocsSearchEndpoint(DocsIndex index) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get(DocsNav.SearchRoute);
        AllowAnonymous();
        Tags("Docs");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-cache";
        var query = DashboardUrls.Query(HttpContext, DocsNav.SearchQuery).Trim();
        if (query.Length > DocsNav.SearchLimit)
        {
            query = query[..DocsNav.SearchLimit];
        }

        var result = await index.SearchAsync(query);
        var parameters = DashboardResponses.Parameters(
            (nameof(DocsSearchResults.Query), query),
            (nameof(DocsSearchResults.Result), result));
        return DatastarResults.Patch<DocsSearchResults>(parameters, DocsNav.SearchResultsSelector, DatastarPatchMode.Replace);
    }
}

public sealed class DocsFindEndpoint(DocsIndex index) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(DocsNav.FindRoute);
        AllowAnonymous();
        Tags("Docs");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-cache";
        var result = await index.SearchAsync(DashboardUrls.Query(HttpContext, DocsNav.SearchQuery), 6);
        return Results.Json(result.Hits.Select(static hit => new { title = hit.Title, section = hit.Section, href = hit.Href }));
    }
}
