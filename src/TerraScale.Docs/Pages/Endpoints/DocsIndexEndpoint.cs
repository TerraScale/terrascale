using Microsoft.AspNetCore.Components;
using TerraScale.Docs.Pages.Models;
using TerraScale.Docs.Pages.ViewModels;
using TerraScale.Docs.Pages.Views;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Razor;
using TerraScale.Ui.Runtime;

namespace TerraScale.Docs.Pages.Endpoints;

public sealed class DocsIndexEndpoint(DashboardSession session, DashboardOptions options, DocsIndex index)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(DashboardUrls.Docs);
        AllowAnonymous();
        Tags("Docs");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var page = DocsCatalog.Overview;
        var sessionTask = session.ResolveAsync(HttpContext, cancellationToken).AsTask();
        var contentTask = index.GetAsync(page).AsTask();
        await Task.WhenAll(sessionTask, contentTask);
        var signedIn = await sessionTask switch
        {
            DashboardUser => true,
            DashboardAnonymous => false,
            DashboardUnavailable => false,
        };
        var content = await contentTask;
        var (previous, next) = DocsCatalog.Adjacent(page.Slug);
        HttpContext.Response.Headers.CacheControl = "no-cache";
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
