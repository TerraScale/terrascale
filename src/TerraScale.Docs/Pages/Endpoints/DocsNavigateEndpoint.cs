using TerraScale.Docs.Pages.Models;
using TerraScale.Docs.Pages.ViewModels;
using TerraScale.Docs.Pages.Views;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;
using TerraScale.Ui.Runtime;

namespace TerraScale.Docs.Pages.Endpoints;

public sealed class DocsNavigateEndpoint(DocsIndex index) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get(DocsNav.NavigateRoute);
        AllowAnonymous();
        Tags("Docs");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-cache";
        var target = DocsNav.ParseTarget(DashboardUrls.Query(HttpContext, DocsNav.NavigateQuery));
        var outcome = DocsCatalog.Find(target.Slug);
        return outcome switch
        {
            DocsPageFound found => StreamFound(found.Page, await index.HeadingsAsync(found.Page), target.Hash),
            DocsPageMissing missing => StreamMissing(missing.Slug),
        };
    }

    private static DatastarResponse StreamFound(DocsPageEntry page, IReadOnlyList<DocsHeading> headings, string hash)
    {
        var (previous, next) = DocsCatalog.Adjacent(page.Slug);
        var signals = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [DocsNav.SlugSignal] = page.Slug,
            [DocsNav.LoadingSignal] = false,
            [DocsNav.NavSignal] = false,
            [DocsNav.TitleSignal] = page.Title,
        };
        var articleParams = DashboardResponses.Parameters(
            (nameof(DocsArticle.Page), page),
            (nameof(DocsArticle.Previous), previous),
            (nameof(DocsArticle.Next), next));
        var tocParams = DashboardResponses.Parameters((nameof(DocsToc.Headings), headings));
        var title = DashboardJson.JsString(page.DocumentTitle);
        var scroll = hash.Length > 0
            ? $"const target = document.getElementById({DashboardJson.JsString(hash)}); if (target) {{ target.scrollIntoView(); }} else {{ window.scrollTo({{ top: 0, behavior: 'instant' }}); }}"
            : "window.scrollTo({ top: 0, behavior: 'instant' });";
        return DatastarResults.Stream(async (writer, ct) =>
        {
            await writer.PatchSignalsAsync(DashboardResponses.Signals(signals), cancellationToken: ct);
            await writer.PatchComponentAsync<DocsArticle>(articleParams, DocsNav.ArticleSelector, DatastarPatchMode.Outer, ct);
            await writer.PatchComponentAsync<DocsToc>(tocParams, DocsNav.TocSelector, DatastarPatchMode.Outer, ct);
            await writer.PatchComponentAsync<DocsSearchResults>(null, DocsNav.SearchResultsSelector, DatastarPatchMode.Outer, ct);
            await writer.ExecuteScriptAsync($"document.title = {title}; {scroll}", autoRemove: true, ct);
        });
    }

    private static DatastarResponse StreamMissing(string missingSlug)
    {
        var signals = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [DocsNav.SlugSignal] = "__missing__",
            [DocsNav.LoadingSignal] = false,
            [DocsNav.NavSignal] = false,
            [DocsNav.TitleSignal] = "Not found",
        };
        var articleParams = DashboardResponses.Parameters((nameof(DocsArticle.MissingSlug), missingSlug));
        var title = DashboardJson.JsString("Not found · TerraScale Docs");
        return DatastarResults.Stream(async (writer, ct) =>
        {
            await writer.PatchSignalsAsync(DashboardResponses.Signals(signals), cancellationToken: ct);
            await writer.PatchComponentAsync<DocsArticle>(articleParams, DocsNav.ArticleSelector, DatastarPatchMode.Outer, ct);
            await writer.PatchComponentAsync<DocsToc>(null, DocsNav.TocSelector, DatastarPatchMode.Outer, ct);
            await writer.PatchComponentAsync<DocsSearchResults>(null, DocsNav.SearchResultsSelector, DatastarPatchMode.Outer, ct);
            await writer.ExecuteScriptAsync($"document.title = {title}; window.scrollTo({{ top: 0, behavior: 'instant' }});", autoRemove: true, ct);
        });
    }
}
