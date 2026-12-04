using Microsoft.AspNetCore.Http.HttpResults;
using TerraScale.Dashboard.Components;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Razor;

namespace TerraScale.Dashboard.Pages.Shell;

public sealed class AppShellEndpoint(DashboardSession session, DashboardSdkFactory sdk, DashboardOptions options) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/app/{tab?}");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        var tabKey = DashboardUrls.Route(HttpContext, "tab");
        var tab = tabKey.Length == 0 ? DashboardTabs.Default : DashboardTabs.Find(tabKey);
        if (tab is null)
        {
            return Results.Redirect(DashboardUrls.AppHome);
        }

        return await session.ResolveAsync(HttpContext, cancellationToken) switch
        {
            DashboardUser user => await RenderAsync(user, tab, cancellationToken),
            DashboardAnonymous => SignInPrompt(tab),
            DashboardUnavailable unavailable => Unavailable(unavailable, tab),
        };
    }

    private async ValueTask<IResult> RenderAsync(DashboardUser user, DashboardTab tab, CancellationToken cancellationToken)
    {
        var listed = await sdk.ForToken(HttpContext, user.Token).Projects.ListAsync(cancellationToken);
        var (projects, error) = ProjectsOf(listed);
        var active = SelectProject(projects);
        if (active is not null && !string.Equals(active.Id, DashboardCookies.Read(HttpContext, DashboardCookies.Project), StringComparison.Ordinal))
        {
            DashboardCookies.SetProject(HttpContext, active.Id);
        }

        return RazorResults.Page<AppShell>(DashboardResponses.Parameters(
            (nameof(AppShell.User), user),
            (nameof(AppShell.Options), options),
            (nameof(AppShell.Tab), tab),
            (nameof(AppShell.Projects), projects),
            (nameof(AppShell.ActiveProjectId), active?.Id),
            (nameof(AppShell.ProjectsError), error),
            (nameof(AppShell.StreamUrl), DashboardTabs.StreamUrl(tab.Key, active?.Id, HttpContext.Request.Query))));
    }

    private static (IReadOnlyList<ProjectInfo> Projects, DashboardError? Error) ProjectsOf(ListProjectsOutcome outcome) => outcome switch
    {
        IReadOnlyList<ProjectInfo> items => (items, null),
        ApiFailure failure => ([], DashboardErrorMapper.Map(failure)),
    };

    private ProjectInfo? SelectProject(IReadOnlyList<ProjectInfo> projects)
    {
        var requested = DashboardUrls.Query(HttpContext, DashboardTabScopes.ProjectQuery);
        var remembered = DashboardCookies.Read(HttpContext, DashboardCookies.Project);
        return projects.FirstOrDefault(p => string.Equals(p.Id, requested, StringComparison.Ordinal))
            ?? projects.FirstOrDefault(p => string.Equals(p.Id, remembered, StringComparison.Ordinal))
            ?? (projects.Count > 0 ? projects[0] : null);
    }

    private RazorComponentResult<ShellMessagePage> SignInPrompt(DashboardTab tab) =>
        RazorResults.Page<ShellMessagePage>(DashboardResponses.Parameters(
            (nameof(ShellMessagePage.Heading), "Sign in to the TerraScale console"),
            (nameof(ShellMessagePage.Message), $"{tab.Label} needs a signed-in account. Your session may have expired."),
            (nameof(ShellMessagePage.PrimaryUrl), DashboardUrls.LoginFor(DashboardUrls.CurrentPathAndQuery(HttpContext))),
            (nameof(ShellMessagePage.PrimaryLabel), "Sign in"),
            (nameof(ShellMessagePage.SecondaryUrl), DashboardUrls.WithNext(DashboardUrls.Register, DashboardUrls.SafeNext(DashboardUrls.CurrentPathAndQuery(HttpContext)))),
            (nameof(ShellMessagePage.SecondaryLabel), "Create an account")));

    private static RazorComponentResult<ShellMessagePage> Unavailable(DashboardUnavailable unavailable, DashboardTab tab) =>
        RazorResults.Page<ShellMessagePage>(
            DashboardResponses.Parameters(
                (nameof(ShellMessagePage.Heading), "Console temporarily unavailable"),
                (nameof(ShellMessagePage.Error), DashboardErrorMapper.Map(unavailable.Failure)),
                (nameof(ShellMessagePage.PrimaryUrl), DashboardTabs.PageUrl(tab.Key, null)),
                (nameof(ShellMessagePage.PrimaryLabel), "Try again")),
            StatusCodes.Status503ServiceUnavailable);
}
