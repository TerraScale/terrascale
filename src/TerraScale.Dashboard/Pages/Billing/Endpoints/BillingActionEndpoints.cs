using System.Globalization;
using TerraScale.Dashboard.Pages.Billing.Models;
using TerraScale.Dashboard.Pages.Billing.ViewModels;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Billing.Endpoints;

public abstract class BillingActionEndpoint(DashboardTabScopes scopes, BillingViewModel viewModel) : EndpointWithoutRequest<DatastarResponse>
{
    protected BillingViewModel ViewModel => viewModel;

    protected abstract string ActionPath { get; }

    public override void Configure()
    {
        Post($"/app/_/billing/{ActionPath}");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondAsync(HttpContext, BillingRoutes.Key, scope => RunAsync(scope, cancellationToken), cancellationToken);

    protected abstract ValueTask<BillingCommandOutcome> ExecuteAsync(DashboardTabScope scope, CancellationToken cancellationToken);

    private async ValueTask<DatastarResponse> RunAsync(DashboardTabScope scope, CancellationToken cancellationToken) =>
        await ExecuteAsync(scope, cancellationToken) switch
        {
            BillingRedirected redirected => DatastarResults.Redirect(redirected.Url),
            BillingValidationFailed invalid => DashboardResponses.Toast(DashboardTones.Warn, invalid.Message, invalid.Title),
            BillingUnavailable unavailable => DashboardResponses.Toast(DashboardTones.Info, unavailable.Message, unavailable.Title),
            BillingRedirectBlocked blocked => DashboardResponses.Toast(
                DashboardTones.Danger,
                $"{blocked.Destination} returned an unsafe redirect URL.",
                "Redirect blocked"),
            BillingApiFailed failed => DashboardResponses.Toast(failed.Error.Tone, failed.Error.Message, failed.Error.Title),
        };
}

public sealed class BillingCheckoutActionEndpoint(DashboardTabScopes scopes, BillingViewModel viewModel) : BillingActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "checkout";

    protected override async ValueTask<BillingCommandOutcome> ExecuteAsync(DashboardTabScope scope, CancellationToken cancellationToken)
    {
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        return await ViewModel.CreateCheckoutAsync(
            scope.Client,
            scope.ProjectId,
            new CreateCheckoutInput(form["planSlug"], BillingRequest.RequestBase(HttpContext)),
            cancellationToken);
    }
}

public sealed class BillingPortalActionEndpoint(DashboardTabScopes scopes, BillingViewModel viewModel) : BillingActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "portal";

    protected override ValueTask<BillingCommandOutcome> ExecuteAsync(DashboardTabScope scope, CancellationToken cancellationToken) =>
        ViewModel.CreatePortalSessionAsync(scope.Client, scope.ProjectId, BillingRequest.RequestBase(HttpContext), cancellationToken);
}

public sealed class BillingBudgetActionEndpoint(DashboardTabScopes scopes, BillingViewModel viewModel) : BillingActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "request-budget";

    protected override async ValueTask<BillingCommandOutcome> ExecuteAsync(DashboardTabScope scope, CancellationToken cancellationToken)
    {
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        if (!int.TryParse(form["rate"], NumberStyles.None, CultureInfo.InvariantCulture, out var rate)
            || !decimal.TryParse(form["cap"], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var cap)
            || cap is < 0 or > 1000 || decimal.Round(cap, 2) != cap)
        {
            return new BillingValidationFailed("Invalid budget", "Choose an amount up to $1,000 with at most two decimal places.");
        }

        var request = new SetRequestBudget(form["period"], form["planSlug"], rate, (int)(cap * 100));
        return await scope.Client.Billing.SetRequestBudgetAsync(request, cancellationToken) switch
        {
            RequestBudget => new BillingRedirected(DashboardTabs.PageUrl(BillingRoutes.Key, scope.ProjectId)),
            ApiFailure failure => new BillingApiFailed(DashboardErrorMapper.Map(failure)),
        };
    }
}
