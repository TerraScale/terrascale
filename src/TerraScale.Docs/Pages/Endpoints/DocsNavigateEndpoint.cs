using TerraScale.Docs.Pages.Models;
using TerraScale.Docs.Pages.ViewModels;
using TerraScale.Docs.Pages.Views;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;
using TerraScale.Ui.Runtime;

namespace TerraScale.Docs.Pages.Endpoints;

public sealed class DocsNavigateEndpoint(DocsIndex index, DashboardOptions options)
    : EndpointWithoutRequest<DatastarResponse>
{
    private const string MissingTitle = "Not found · TerraScale Docs";
    private const string MissingDescription = "TerraScale documentation: a multi-region document database with real foreign keys, live queries, webhooks, auth, files and billing.";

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
            DocsPageFound found => StreamFound(
                found.Page,
                await index.GetAsync(found.Page),
                target.Hash,
                !string.Equals(found.Page.Slug, target.Slug, StringComparison.Ordinal)),
            DocsPageMissing missing => StreamMissing(missing.Slug),
        };
    }

    private DatastarResponse StreamFound(DocsPageEntry page, DocsPageContent? content, string hash, bool canonicalize)
    {
        var (previous, next) = DocsCatalog.Adjacent(page.Slug);
        var signals = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [DocsNav.SlugSignal] = page.Slug,
            [DocsNav.LoadingSignal] = false,
            [DocsNav.NavSignal] = false,
            [DocsNav.TitleSignal] = page.Title,
        };
        var canonicalHref = hash.Length > 0 ? $"{page.Href}#{hash}" : page.Href;
        var replaceUrl = canonicalize ? $"history.replaceState(null, '', {DashboardJson.JsString(canonicalHref)}); " : string.Empty;
        var origin = options.PublicUri.GetLeftPart(UriPartial.Authority);
        var canonical = $"{origin}{page.Href}";
        var ogType = page.Slug.Length > 0 ? "article" : "website";
        var ogImage = $"{origin}/assets/og-card.png";
        var logo = $"{origin}/assets/logo.svg";
        var jsonLd = DocsJsonLd.ForPage(page, origin, ogImage, logo);
        var metaScript = MetaUpdateScript(page.DocumentTitle, page.Description, ogType, canonical, null, jsonLd, ogImage);
        var scroll = hash.Length > 0
            ? $"const target = document.getElementById({DashboardJson.JsString(hash)}); if (target) {{ target.scrollIntoView(); }} else {{ window.scrollTo({{ top: 0, behavior: 'instant' }}); }}"
            : "window.scrollTo({ top: 0, behavior: 'instant' });";
        return DatastarResults.Stream(async (writer, ct) =>
        {
            await writer.PatchSignalsAsync(DashboardResponses.Signals(signals), cancellationToken: ct);
            if (content is not null)
            {
                await writer.PatchElementsAsync(content.ArticleHtml, DocsNav.ArticleSelector, DatastarPatchMode.Outer, ct);
                await writer.PatchElementsAsync(content.TocHtml, DocsNav.TocSelector, DatastarPatchMode.Outer, ct);
            }
            else
            {
                var articleParams = DashboardResponses.Parameters(
                    (nameof(DocsArticle.Page), page),
                    (nameof(DocsArticle.Previous), previous),
                    (nameof(DocsArticle.Next), next));
                var tocParams = DashboardResponses.Parameters((nameof(DocsToc.Headings), Array.Empty<DocsHeading>()));
                await writer.PatchComponentAsync<DocsArticle>(articleParams, DocsNav.ArticleSelector, DatastarPatchMode.Outer, ct);
                await writer.PatchComponentAsync<DocsToc>(tocParams, DocsNav.TocSelector, DatastarPatchMode.Outer, ct);
            }

            await writer.ExecuteScriptAsync($"{replaceUrl}{metaScript} document.dispatchEvent(new Event('ts-docs-navigated')); {scroll}", autoRemove: true, ct);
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
        var metaScript = MetaUpdateScript(MissingTitle, MissingDescription, "website", null, "noindex, nofollow", null, null);
        return DatastarResults.Stream(async (writer, ct) =>
        {
            await writer.PatchSignalsAsync(DashboardResponses.Signals(signals), cancellationToken: ct);
            await writer.PatchComponentAsync<DocsArticle>(articleParams, DocsNav.ArticleSelector, DatastarPatchMode.Outer, ct);
            await writer.PatchComponentAsync<DocsToc>(null, DocsNav.TocSelector, DatastarPatchMode.Outer, ct);
            await writer.ExecuteScriptAsync($"{metaScript} document.dispatchEvent(new Event('ts-docs-navigated')); window.scrollTo({{ top: 0, behavior: 'instant' }});", autoRemove: true, ct);
        });
    }

    private static string MetaUpdateScript(
        string title,
        string description,
        string ogType,
        string? canonical,
        string? robots,
        string? jsonLd,
        string? ogImage)
    {
        var jsTitle = DashboardJson.JsString(title);
        var jsDescription = DashboardJson.JsString(description);
        var jsOgType = DashboardJson.JsString(ogType);
        var jsCanonical = canonical is null ? "null" : DashboardJson.JsString(canonical);
        var jsRobots = robots is null ? "null" : DashboardJson.JsString(robots);
        var jsJsonLd = jsonLd is null ? "null" : DashboardJson.JsString(jsonLd);
        var jsOgImage = ogImage is null ? "null" : DashboardJson.JsString(ogImage);
        return $"if (window.__tsDocsMeta) {{ window.__tsDocsMeta({{ title: {jsTitle}, description: {jsDescription}, ogType: {jsOgType}, canonical: {jsCanonical}, robots: {jsRobots}, jsonLd: {jsJsonLd}, ogImage: {jsOgImage} }}); }} else {{ document.title = {jsTitle}; }}";
    }
}
