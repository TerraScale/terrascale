using TerraScale.Dashboard.Pages.Billing.Models;
using TerraScale.Dashboard.Pages.Billing.ViewModels;
using TerraScale.Dashboard.Pages.Billing.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Billing.Endpoints;

internal static class BillingRenderer
{
    private const string CheckoutSlotSelector = "#billing-checkout-slot";

    public static DatastarResponse Fragment(BillingViewModel viewModel, DashboardTabScope scope) =>
        DatastarResults.Stream((writer, cancellationToken) => RenderAsync(viewModel, writer, scope, null, cancellationToken));

    public static async ValueTask RenderAsync(
        BillingViewModel viewModel,
        DatastarWriter writer,
        DashboardTabScope scope,
        DashboardLiveEvent? trigger,
        CancellationToken cancellationToken)
    {
        _ = await RenderModelAsync(viewModel, writer, scope, trigger, cancellationToken);
    }

    private static async ValueTask<BillingTabModel> RenderModelAsync(
        BillingViewModel viewModel,
        DatastarWriter writer,
        DashboardTabScope scope,
        DashboardLiveEvent? trigger,
        CancellationToken cancellationToken)
    {
        var model = await viewModel.LoadAsync(scope, trigger, cancellationToken);
        await DashboardResponses.PatchTabAsync<BillingTab>(writer, DashboardResponses.Parameters((nameof(BillingTab.Model), model)), cancellationToken);
        return model;
    }

    public static async ValueTask RenderCheckoutAsync(
        BillingViewModel viewModel,
        DashboardLiveFeed live,
        DatastarWriter writer,
        DashboardTabScope scope,
        string checkout,
        CancellationToken cancellationToken)
    {
        var rendered = live.RenderMark();
        var model = await RenderModelAsync(viewModel, writer, scope, null, cancellationToken);
        var hasActiveSubscription = model.HasLiveSubscription && !model.Suspended;
        await writer.PatchComponentAsync<CheckoutBanner>(
            DashboardResponses.Parameters(
                (nameof(CheckoutBanner.Checkout), checkout),
                (nameof(CheckoutBanner.ActivePlanName), model.EffectiveName),
                (nameof(CheckoutBanner.HasLiveSubscription), hasActiveSubscription)),
            CheckoutSlotSelector,
            DatastarPatchMode.Inner,
            cancellationToken);
        await DashboardResponses.ReplaceUrlAsync(writer, DashboardTabs.PageUrl(BillingRoutes.Key, scope.ProjectId), cancellationToken);
        await DashboardResponses.RepointStreamAsync(
            writer,
            DashboardLiveFeed.WithRenderMark(DashboardTabs.StreamUrl(BillingRoutes.Key, scope.ProjectId), rendered),
            cancellationToken);
    }
}

public sealed class BillingTabEndpoint(DashboardTabScopes scopes, BillingViewModel viewModel) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get("/app/_/tabs/billing");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondAsync(
            HttpContext,
            BillingRoutes.Key,
            scope => ValueTask.FromResult(BillingRenderer.Fragment(viewModel, scope)),
            cancellationToken);
}

public sealed class BillingStreamEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, BillingViewModel viewModel)
    : EndpointWithoutRequest<DatastarResponse>, IWorkspaceFrame
{
    ValueTask IWorkspaceFrame.RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        BillingRenderer.RenderAsync(viewModel, writer, scope, null, cancellationToken);

    public override void Configure()
    {
        Get("/app/_/stream/billing");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondStreamAsync(HttpContext, BillingRoutes.Key, scope =>
        {
            var checkout = BillingRequest.CheckoutOf(HttpContext);
            return ValueTask.FromResult(live.Stream(
                scope,
                (writer, trigger, ct) => trigger is null && checkout is { } submitted
                    ? BillingRenderer.RenderCheckoutAsync(viewModel, live, writer, scope, submitted, ct)
                    : BillingRenderer.RenderAsync(viewModel, writer, scope, trigger, ct),
                BillingRoutes.Relevant,
                DashboardUrls.Query(HttpContext, DashboardLiveFeed.RenderedQuery)));
        }, cancellationToken);
}
