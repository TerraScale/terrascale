using Microsoft.AspNetCore.Http.HttpResults;
using TerraScale.Docs.Pages.Models;
using TerraScale.Docs.Pages.ViewModels;
using TerraScale.Docs.Pages.Views;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Razor;
using TerraScale.Ui.Runtime;

namespace TerraScale.Docs.Pages.Endpoints;

public sealed class DocsPageEndpoint(DashboardSession session, DashboardOptions options, DocsIndex index)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/docs/{slug}");
        AllowAnonymous();
        Tags("Docs");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var slug = DashboardUrls.Route(HttpContext, "slug");
        var signedIn = await session.ResolveAsync(HttpContext, cancellationToken) switch
        {
            DashboardUser => true,
            DashboardAnonymous => false,
            DashboardUnavailable => false,
        };
        HttpContext.Response.Headers.CacheControl = "no-cache";
        return DocsCatalog.Find(slug) switch
        {
            DocsPageFound found when !string.Equals(found.Page.Slug, slug, StringComparison.Ordinal) => Results.Redirect(found.Page.Href, permanent: true),
            DocsPageFound found => RenderFound(found.Page, await index.HeadingsAsync(found.Page), signedIn),
            DocsPageMissing missing => RazorResults.Page<DocsShell>(
                DashboardResponses.Parameters(
                    (nameof(DocsShell.Options), options),
                    (nameof(DocsShell.SignedIn), signedIn),
                    (nameof(DocsShell.MissingSlug), missing.Slug)),
                StatusCodes.Status404NotFound),
        };
    }

    private RazorComponentResult<DocsShell> RenderFound(DocsPageEntry page, IReadOnlyList<DocsHeading> headings, bool signedIn)
    {
        var (previous, next) = DocsCatalog.Adjacent(page.Slug);
        return RazorResults.Page<DocsShell>(DashboardResponses.Parameters(
            (nameof(DocsShell.Options), options),
            (nameof(DocsShell.SignedIn), signedIn),
            (nameof(DocsShell.Page), page),
            (nameof(DocsShell.Headings), headings),
            (nameof(DocsShell.Previous), previous),
            (nameof(DocsShell.Next), next)));
    }
}
