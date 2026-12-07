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
        var signedIn = await session.ResolveAsync(HttpContext, cancellationToken) switch
        {
            DashboardUser => true,
            DashboardAnonymous => false,
            DashboardUnavailable => false,
        };
        var page = DocsCatalog.Overview;
        var (previous, next) = DocsCatalog.Adjacent(page.Slug);
        HttpContext.Response.Headers.CacheControl = "no-cache";
        return RazorResults.Page<DocsShell>(DashboardResponses.Parameters(
            (nameof(DocsShell.Options), options),
            (nameof(DocsShell.SignedIn), signedIn),
            (nameof(DocsShell.Page), page),
            (nameof(DocsShell.Headings), await index.HeadingsAsync(page)),
            (nameof(DocsShell.Previous), previous),
            (nameof(DocsShell.Next), next)));
    }
}
