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
            BillingApplied applied => DatastarResults.Stream(async (writer, ct) =>
            {
                await BillingRenderer.RenderAsync(viewModel, writer, scope, null, ct);
                await DashboardResponses.PatchToastAsync(writer, DashboardTones.Ok, applied.Message, applied.Title, ct);
            }),
            BillingValidationFailed invalid => DashboardResponses.Toast(DashboardTones.Warn, invalid.Message, invalid.Title),
            BillingUnavailable unavailable => DashboardResponses.Toast(DashboardTones.Warn, unavailable.Message, unavailable.Title),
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
        var provider = form["provider"] is { Length: > 0 } requested ? requested : null;
        return await ViewModel.CreateCheckoutAsync(
            scope.Client,
            scope.ProjectId,
            new CreateCheckoutInput(form["planSlug"], BillingRequest.RequestHost(HttpContext), provider),
            cancellationToken);
    }
}

public sealed class BillingPortalActionEndpoint(DashboardTabScopes scopes, BillingViewModel viewModel) : BillingActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "portal";

    protected override ValueTask<BillingCommandOutcome> ExecuteAsync(DashboardTabScope scope, CancellationToken cancellationToken) =>
        ViewModel.CreatePortalSessionAsync(scope.Client, scope.ProjectId, BillingRequest.RequestHost(HttpContext), cancellationToken);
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
            RequestBudget { Stopped: true } => new BillingApplied("Extra operations stopped", "Extra database operations are stopped for this month. Charges already incurred stay."),
            RequestBudget { CapCents: 0 } => new BillingApplied("Extra operations off", "Pro stops at the included operations until you authorize a monthly cap."),
            RequestBudget applied => new BillingApplied("Automatic billing authorized", $"Extra database operations can use up to ${(applied.CapCents / 100m).ToString("F2", CultureInfo.InvariantCulture)} this month."),
            ApiFailure failure => failure switch
            {
                ValidationFailed v => new BillingValidationFailed("Budget not updated", v.Message),
                _ => new BillingApiFailed(DashboardErrorMapper.Map(failure)),
            },
        };
    }
}

public sealed class BillingStorageBudgetActionEndpoint(DashboardTabScopes scopes, BillingViewModel viewModel) : BillingActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "storage-budget";

    protected override async ValueTask<BillingCommandOutcome> ExecuteAsync(DashboardTabScope scope, CancellationToken cancellationToken)
    {
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        if (!int.TryParse(form["rate"], NumberStyles.None, CultureInfo.InvariantCulture, out var rate)
            || !int.TryParse(form["extra"], NumberStyles.None, CultureInfo.InvariantCulture, out var extra))
        {
            return new BillingValidationFailed("Invalid storage limit", "Enter a whole number of extra GiB.");
        }

        var request = new SetStorageBudget(form["planSlug"], rate, extra);
        return await scope.Client.Billing.SetStorageBudgetAsync(request, cancellationToken) switch
        {
            StorageBudget { ExtraGiB: 0 } => new BillingApplied("Extra storage stopped", "Your storage limit is back to the amount included with Pro. Your data stays."),
            StorageBudget applied => new BillingApplied("Extra storage updated", $"Pro may now use {DashboardFormat.Count(applied.ExtraGiB)} GiB of extra storage."),
            ApiFailure failure => failure switch
            {
                ValidationFailed v => new BillingValidationFailed("Storage limit not updated", v.Message),
                _ => new BillingApiFailed(DashboardErrorMapper.Map(failure)),
            },
        };
    }
}

public sealed class BillingProjectPlanActionEndpoint(DashboardTabScopes scopes, BillingViewModel viewModel, DashboardOptions options) : BillingActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => BillingRoutes.ProjectPlanAction;

    protected override async ValueTask<BillingCommandOutcome> ExecuteAsync(DashboardTabScope scope, CancellationToken cancellationToken)
    {
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        return await BillingViewModel.ChangeProjectPlanAsync(scope, options.PlatformProjectId, form["planSlug"], cancellationToken);
    }
}
