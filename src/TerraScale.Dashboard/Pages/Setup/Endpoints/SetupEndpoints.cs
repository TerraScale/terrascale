using TerraScale.Dashboard.Pages.Billing.Endpoints;
using TerraScale.Dashboard.Pages.Setup.Models;
using TerraScale.Dashboard.Pages.Setup.ViewModels;
using TerraScale.Dashboard.Pages.Setup.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Setup.Endpoints;

public sealed class SetupTabEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, SetupViewModel viewModel) : WorkspaceTabEndpoint(scopes, live)
{
    protected override string TabKey => SetupRoutes.Key;

    protected override async ValueTask RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken)
    {
        var model = await viewModel.LoadAsync(scope, view, cancellationToken);
        await DashboardResponses.PatchTabAsync<SetupTab>(writer, DashboardResponses.Parameters((nameof(SetupTab.Model), model)), cancellationToken);
    }
}

public abstract class SetupActionEndpoint(DashboardTabScopes scopes) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => SetupRoutes.Key;

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken) =>
        await RunAsync(scope, form, cancellationToken) switch
        {
            SetupRedirected redirected => Redirect(redirected),
            SetupInvalid invalid => DashboardResponses.Toast(DashboardTones.Warn, invalid.Message, invalid.Title),
            SetupUnavailable unavailable => DashboardResponses.Toast(DashboardTones.Info, unavailable.Message, unavailable.Title),
            SetupFailed failed => DashboardResponses.Toast(failed.Error.Tone, failed.Error.Message, failed.Error.Title),
        };

    protected abstract ValueTask<SetupCommandOutcome> RunAsync(DashboardTabScope scope, DashboardForm form, CancellationToken cancellationToken);

    private DatastarResponse Redirect(SetupRedirected redirected)
    {
        if (redirected.ProjectId is { Length: > 0 } projectId)
        {
            DashboardCookies.SetProject(HttpContext, projectId);
        }

        return DatastarResults.Redirect(redirected.Url);
    }

    protected static string? PlanOf(DashboardForm form)
    {
        ArgumentNullException.ThrowIfNull(form);
        return SetupRoutes.IsPlanSlug(form["plan"]) ? form["plan"] : null;
    }

    protected static string? CheckoutOf(DashboardForm form)
    {
        ArgumentNullException.ThrowIfNull(form);
        return SetupRoutes.CheckoutOf(form["checkout"]);
    }
}

public sealed class SetupCheckoutEndpoint(DashboardTabScopes scopes, SetupViewModel viewModel) : SetupActionEndpoint(scopes)
{
    protected override string ActionPath => "checkout";

    protected override ValueTask<SetupCommandOutcome> RunAsync(DashboardTabScope scope, DashboardForm form, CancellationToken cancellationToken)
    {
        var provider = form["provider"] is { Length: > 0 } requested ? requested : null;
        return viewModel.StartCheckoutAsync(scope.Client, new SetupCheckoutInput(form["planSlug"], BillingRequest.RequestHost(HttpContext), provider), cancellationToken);
    }
}

public sealed class SetupProjectEndpoint(DashboardTabScopes scopes) : SetupActionEndpoint(scopes)
{
    protected override string ActionPath => "project";

    protected override ValueTask<SetupCommandOutcome> RunAsync(DashboardTabScope scope, DashboardForm form, CancellationToken cancellationToken) =>
        SetupViewModel.CreateProjectAsync(scope.Client, scope.User.Id, new SetupProjectInput(form["name"], PlanOf(form), CheckoutOf(form)), cancellationToken);
}

public sealed class SetupDatabaseEndpoint(DashboardTabScopes scopes) : SetupActionEndpoint(scopes)
{
    protected override string ActionPath => "database";

    protected override ValueTask<SetupCommandOutcome> RunAsync(DashboardTabScope scope, DashboardForm form, CancellationToken cancellationToken) =>
        SetupViewModel.CreateDatabaseAsync(
            scope.Client,
            scope.User.Id,
            DashboardUrls.Query(HttpContext, DashboardTabScopes.ProjectQuery),
            new SetupDatabaseInput(form["name"], form.All("regions"), PlanOf(form), CheckoutOf(form)),
            cancellationToken);
}
