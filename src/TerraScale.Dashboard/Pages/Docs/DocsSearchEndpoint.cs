using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Docs;

public sealed class DocsSearchEndpoint : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get(DocsNav.SearchRoute);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-cache";
        var query = DashboardUrls.Query(HttpContext, DocsNav.SearchQuery).Trim();
        if (query.Length > 128)
        {
            query = query[..128];
        }

        var hits = DocsCatalog.Search(query);
        var parameters = DashboardResponses.Parameters(
            (nameof(DocsSearchResults.Query), query),
            (nameof(DocsSearchResults.Hits), hits));
        return ValueTask.FromResult(DatastarResults.Patch<DocsSearchResults>(parameters, DocsNav.SearchResultsSelector));
    }
}
