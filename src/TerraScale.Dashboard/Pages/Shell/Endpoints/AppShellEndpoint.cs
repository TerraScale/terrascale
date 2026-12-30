using TerraScale.Dashboard.Pages.Functions.Models;
using Microsoft.AspNetCore.Http.HttpResults;
using TerraScale.Dashboard.Components;
using TerraScale.Dashboard.Pages.Setup.Models;
using TerraScale.Dashboard.Pages.Shell.Models;
using TerraScale.Dashboard.Pages.Shell.ViewModels;
using TerraScale.Dashboard.Pages.Shell.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Razor;

namespace TerraScale.Dashboard.Pages.Shell.Endpoints;

public sealed class AppShellEndpoint(DashboardSession session, DashboardSdkFactory sdk, WorkspaceTabRenderer tabRenderer, TimeProvider clock) : EndpointWithoutRequest<IResult>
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
        FirstPaint.Begin(HttpContext);
        var tabKey = DashboardUrls.Route(HttpContext, "tab");
        if (string.Equals(tabKey, ShellViewModel.LegacyConnectKey, StringComparison.OrdinalIgnoreCase))
        {
            var projectId = DashboardUrls.Query(HttpContext, DashboardTabScopes.ProjectQuery);
            return Results.Redirect(DashboardTabs.PageUrl(DashboardTabs.DefaultKey, projectId) + DashboardTabs.ConnectAnchor);
        }

        var tab = tabKey.Length == 0 ? DashboardTabs.Default : DashboardTabs.Find(tabKey);
        if (tab is null)
        {
            return Results.Redirect(DashboardUrls.AppHome + HttpContext.Request.QueryString.Value);
        }

        if (tabKey.Length > 0 && !string.Equals(tabKey, tab.Key, StringComparison.Ordinal))
        {
            return Results.Redirect($"/app/{Uri.EscapeDataString(tab.Key)}{HttpContext.Request.QueryString.Value}");
        }

        return await session.ResolveAsync(HttpContext, cancellationToken) switch
        {
            DashboardUser user when tab.Key == FunctionsRoutes.Key && !user.Products.Functions => Results.Redirect(DashboardUrls.AppHome + HttpContext.Request.QueryString.Value),
            DashboardUser user => await RenderAsync(user, tab, cancellationToken),
            DashboardAnonymous anonymous => Results.Redirect(DashboardUrls.LoginFor(DashboardUrls.CurrentPathAndQuery(HttpContext), anonymous.SessionEnded)),
            DashboardUnavailable unavailable => RenderMessage(ShellViewModel.UnavailableMessage(unavailable, DashboardUrls.CurrentPathAndQuery(HttpContext)), StatusCodes.Status503ServiceUnavailable),
        };
    }

    private async ValueTask<IResult> RenderAsync(DashboardUser user, DashboardTab tab, CancellationToken cancellationToken)
    {
        var requested = DashboardUrls.Query(HttpContext, DashboardTabScopes.ProjectQuery);
        var client = sdk.ForToken(HttpContext, user.Token);
        var state = await ShellViewModel.LoadAsync(
            client,
            requested,
            DashboardCookies.Read(HttpContext, DashboardCookies.Project),
            cancellationToken);
        if ((tab.Key is DashboardTabs.AdminKey or DashboardTabs.ConsoleSignInKey) && state.ProjectsError is { } gateProjectsError)
        {
            return RenderMessage(
                new ShellMessageModel("Could not load projects", gateProjectsError, DashboardUrls.CurrentPathAndQuery(HttpContext), "Try again"),
                StatusCodes.Status503ServiceUnavailable);
        }

        if (!user.Products.Allows(tab.Key) || (tab.Key is DashboardTabs.AdminKey or DashboardTabs.ConsoleSignInKey) && !state.PlatformOwner)
        {
            return RazorResults.Page<NotFoundPage>(DashboardResponses.Parameters((nameof(NotFoundPage.SignedIn), true)), StatusCodes.Status404NotFound);
        }

        if (requested.Length > 0 && state.ActiveProject is null)
        {
            var error = state.ProjectsError ?? new DashboardError(
                "Project unavailable", "This project no longer exists or you no longer have access.",
                StatusCodes.Status404NotFound, DashboardTones.Warn, ApiErrorCodes.ProjectNotFound);
            var message = state.ProjectsError is null
                ? new ShellMessageModel("Choose another project", error, DashboardTabs.PageUrl(DashboardTabs.ProjectsKey, null), "Open Projects")
                : new ShellMessageModel("Could not load projects", error, DashboardUrls.CurrentPathAndQuery(HttpContext), "Try again");
            return RenderMessage(message, state.ProjectsError is null ? StatusCodes.Status404NotFound : StatusCodes.Status503ServiceUnavailable);
        }

        if (SetupRoutes.StartsFirstRun(tab, requested, state))
        {
            return Results.Redirect(SetupRoutes.PageUrl());
        }

        if (tab.Key == DashboardTabs.DatabasesKey
            && requested.Length > 0
            && TerraScale.Dashboard.Pages.Queues.Models.QueuesRoutes.RedirectFromDatabases(HttpContext.Request.Query, requested) is { } queueRedirect)
        {
            return Results.Redirect(queueRedirect);
        }

        state = await ShellViewModel.WithFirstStepsAsync(HttpContext, client, user, state, clock.GetUtcNow(), cancellationToken);
        ShellRequest.RememberProject(HttpContext, state.ActiveProject);
        var initial = await tabRenderer.RenderAsync(user, client, tab, state, HttpContext.Request.Query, cancellationToken);
        var streamUrl = initial is not null && (initial.StreamUrl is null || !FirstPaint.NeedsRefresh(HttpContext))
            ? initial.StreamUrl
            : DashboardTabs.FeedUrl(tab, state.ActiveProject?.Id, HttpContext.Request.Query);
        return RazorResults.Page<AppShell>(DashboardResponses.Parameters(
            (nameof(AppShell.User), user),
            (nameof(AppShell.ShellVersion), state.VersionFor(user)),
            (nameof(AppShell.Tab), tab),
            (nameof(AppShell.Projects), state.Projects),
            (nameof(AppShell.ActiveProjectId), state.ActiveProject?.Id),
            (nameof(AppShell.ProjectsError), state.ProjectsError),
            (nameof(AppShell.Summary), state.Summary),
            (nameof(AppShell.PlatformOwner), state.PlatformOwner),
            (nameof(AppShell.SetupOpen), state.SetupOpen),
            (nameof(AppShell.Early), state.Early),
            (nameof(AppShell.EndedKeys), state.EndedKeys),
            (nameof(AppShell.StreamUrl), streamUrl),
            (nameof(AppShell.InitialContent), initial?.Html),
            (nameof(AppShell.CanonicalScript), initial?.CanonicalScript)));
    }

    private static RazorComponentResult<ShellMessagePage> RenderMessage(ShellMessageModel model, int statusCode) =>
        RazorResults.Page<ShellMessagePage>(
            DashboardResponses.Parameters((nameof(ShellMessagePage.Model), model)),
            statusCode);
}
