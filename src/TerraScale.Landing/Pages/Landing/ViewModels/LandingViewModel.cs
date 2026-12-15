using TerraScale.Landing.Pages.Landing.Models;
using TerraScale.Ui.Runtime;

namespace TerraScale.Landing.Pages.Landing.ViewModels;

public sealed class LandingViewModel(
    DashboardSession session,
    DashboardOptions options,
    LandingHealthCache healthCache)
{
    public const string HealthPollRoute = "/_/landing/health";
    public const string HealthTargetId = "landing-health";

    public static readonly TimeSpan HealthPollInterval = TimeSpan.FromSeconds(30);

    public async ValueTask<LandingPageModel> LoadAsync(HttpContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var healthTask = healthCache.GetAsync(context, cancellationToken).AsTask();
        var plansTask = healthCache.GetPlansAsync(context, cancellationToken).AsTask();
        var sessionTask = session.ResolveAsync(context, cancellationToken).AsTask();
        await Task.WhenAll(healthTask, plansTask, sessionTask);
        var signedIn = await sessionTask switch
        {
            DashboardUser => true,
            DashboardAnonymous => false,
            DashboardUnavailable => false,
        };
        var health = await healthTask;
        var (plans, plansError) = PlansOf(await plansTask);
        return new LandingPageModel(options.PublicUri, signedIn, health, plans, plansError);
    }

    private static (IReadOnlyList<BillingPlan> Plans, DashboardError? Error) PlansOf(ListBillingPlansOutcome outcome) => outcome switch
    {
        IReadOnlyList<BillingPlan> listed => (listed, null),
        ApiFailure failure => ([], DashboardErrorMapper.Map(failure)),
    };
}
