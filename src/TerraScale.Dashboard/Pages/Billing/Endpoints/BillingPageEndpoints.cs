using TerraScale.Dashboard.Pages.Billing.Models;
using TerraScale.Dashboard.Pages.Billing.ViewModels;
using TerraScale.Dashboard.Pages.Billing.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Billing.Endpoints;

internal static class BillingRenderer
{
    public static DatastarResponse Fragment(BillingViewModel viewModel, DashboardTabScope scope, string? checkout) =>
        DatastarResults.Stream((writer, cancellationToken) => RenderAsync(viewModel, writer, scope, checkout, null, cancellationToken));

    public static async ValueTask RenderAsync(
        BillingViewModel viewModel,
        DatastarWriter writer,
        DashboardTabScope scope,
        string? checkout,
        DashboardLiveEvent? trigger,
        CancellationToken cancellationToken)
    {
        var model = await viewModel.LoadAsync(scope.Client, scope.ProjectId, checkout, trigger, cancellationToken);
        await DashboardResponses.PatchTabAsync<BillingTab>(writer, DashboardResponses.Parameters((nameof(BillingTab.Model), model)), cancellationToken);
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
            scope => ValueTask.FromResult(BillingRenderer.Fragment(viewModel, scope, BillingRequest.CheckoutOf(HttpContext))),
            cancellationToken);
}

public sealed class BillingStreamEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, BillingViewModel viewModel)
    : EndpointWithoutRequest<DatastarResponse>
{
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
                (writer, trigger, ct) => BillingRenderer.RenderAsync(viewModel, writer, scope, checkout, trigger, ct),
                BillingRoutes.Relevant));
        }, cancellationToken);
}
