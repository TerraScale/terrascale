using TerraScale.Dashboard.Pages.Billing.Models;
using TerraScale.Dashboard.Pages.Usage.Models;
using TerraScale.Dashboard.Pages.Usage.ViewModels;
using TerraScale.Dashboard.Pages.Usage.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Usage.Endpoints;

internal static class UsageRenderer
{
    public static DatastarResponse Fragment(UsageViewModel viewModel, DashboardTabScope scope, string? initialScope = null) =>
        DatastarResults.Stream((writer, cancellationToken) => RenderAsync(viewModel, writer, scope, null, cancellationToken, initialScope));

    public static async ValueTask RenderAsync(
        UsageViewModel viewModel,
        DatastarWriter writer,
        DashboardTabScope scope,
        DashboardLiveEvent? trigger,
        CancellationToken cancellationToken,
        string? initialScope = null)
    {
        var model = await viewModel.LoadAsync(scope, trigger, cancellationToken, initialScope);
        await DashboardResponses.PatchTabAsync<UsageTab>(writer, DashboardResponses.Parameters((nameof(UsageTab.Model), model)), cancellationToken);
    }
}

public sealed class UsageTabEndpoint(DashboardTabScopes scopes, UsageViewModel viewModel) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get("/app/_/tabs/usage");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken)
    {
        var requestedScope = DashboardUrls.Query(HttpContext, "scope");
        return scopes.RespondAsync(
            HttpContext,
            UsageRoutes.Key,
            scope => ValueTask.FromResult(UsageRenderer.Fragment(viewModel, scope, requestedScope)),
            cancellationToken);
    }
}

public sealed class UsageStreamEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, UsageViewModel viewModel)
    : EndpointWithoutRequest<DatastarResponse>, IWorkspaceFrame
{
    ValueTask IWorkspaceFrame.RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        UsageRenderer.RenderAsync(viewModel, writer, scope, null, cancellationToken, view["scope"]);

    public override void Configure()
    {
        Get("/app/_/stream/usage");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken)
    {
        var requestedScope = DashboardUrls.Query(HttpContext, "scope");
        return scopes.RespondStreamAsync(HttpContext, UsageRoutes.Key, scope =>
            ValueTask.FromResult(live.Stream(
                scope,
                (writer, trigger, ct) => UsageRenderer.RenderAsync(viewModel, writer, scope, trigger, ct, requestedScope),
                BillingRoutes.Relevant,
                DashboardUrls.Query(HttpContext, DashboardLiveFeed.RenderedQuery))), cancellationToken);
    }
}
