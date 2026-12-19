using Microsoft.AspNetCore.Components;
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
        Get("/docs/{*slug}");
        AllowAnonymous();
        Tags("Docs");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var slug = DashboardUrls.Route(HttpContext, "slug");
        HttpContext.Response.Headers.CacheControl = "no-cache";
        return DocsCatalog.Find(slug) switch
        {
            DocsPageFound redirected when !string.Equals(redirected.Page.Slug, slug, StringComparison.Ordinal) => Results.Redirect(redirected.Page.Href, permanent: true),
            DocsPageFound found => await RenderFoundAsync(found.Page, cancellationToken),
            DocsPageMissing missing => await RenderMissingAsync(missing.Slug, cancellationToken),
        };
    }

    private async ValueTask<IResult> RenderFoundAsync(DocsPageEntry page, CancellationToken cancellationToken)
    {
        var sessionTask = session.ResolveAsync(HttpContext, cancellationToken).AsTask();
        var contentTask = index.GetAsync(page).AsTask();
        await Task.WhenAll(sessionTask, contentTask);
        var signedIn = await sessionTask switch
        {
            DashboardUser => true,
            DashboardAnonymous => false,
            DashboardUnavailable => false,
        };
        return RenderFound(page, await contentTask, signedIn);
    }

    private async ValueTask<IResult> RenderMissingAsync(string missingSlug, CancellationToken cancellationToken)
    {
        var signedIn = await session.ResolveAsync(HttpContext, cancellationToken) switch
        {
            DashboardUser => true,
            DashboardAnonymous => false,
            DashboardUnavailable => false,
        };
        return RazorResults.Page<DocsShell>(
            DashboardResponses.Parameters(
                (nameof(DocsShell.Options), options),
                (nameof(DocsShell.SignedIn), signedIn),
                (nameof(DocsShell.MissingSlug), missingSlug)),
            StatusCodes.Status404NotFound);
    }

    private RazorComponentResult<DocsShell> RenderFound(DocsPageEntry page, DocsPageContent? content, bool signedIn)
    {
        var (previous, next) = DocsCatalog.Adjacent(page.Slug);
        return RazorResults.Page<DocsShell>(DashboardResponses.Parameters(
            (nameof(DocsShell.Options), options),
            (nameof(DocsShell.SignedIn), signedIn),
            (nameof(DocsShell.Page), page),
            (nameof(DocsShell.Headings), content?.Headings ?? Array.Empty<DocsHeading>()),
            (nameof(DocsShell.ArticleHtml), content is not null ? (MarkupString?)new MarkupString(content.ArticleHtml) : null),
            (nameof(DocsShell.TocHtml), content is not null ? (MarkupString?)new MarkupString(content.TocHtml) : null),
            (nameof(DocsShell.Previous), previous),
            (nameof(DocsShell.Next), next)));
    }
}
