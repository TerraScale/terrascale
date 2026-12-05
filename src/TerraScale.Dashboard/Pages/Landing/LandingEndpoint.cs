using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Razor;

namespace TerraScale.Dashboard.Pages.Landing;

public sealed class LandingEndpoint(DashboardSdkFactory sdk, DashboardSession session, DashboardOptions options, LandingHealthCache healthCache)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var client = sdk.Anonymous(HttpContext);
        var healthTask = healthCache.GetAsync(HttpContext, cancellationToken).AsTask();
        var plansTask = client.Billing.ListPlansAsync(cancellationToken);
        var signedIn = await session.ResolveAsync(HttpContext, cancellationToken) switch
        {
            DashboardUser => true,
            DashboardAnonymous => false,
            DashboardUnavailable => false,
        };
        var health = await healthTask;
        var (plans, plansError) = PlansOf(await plansTask);
        HttpContext.Response.Headers.CacheControl = "no-cache";
        return RazorResults.Page<LandingPage>(DashboardResponses.Parameters(
            (nameof(LandingPage.Options), options),
            (nameof(LandingPage.SignedIn), signedIn),
            (nameof(LandingPage.Health), health),
            (nameof(LandingPage.Plans), plans),
            (nameof(LandingPage.PlansError), plansError)));
    }

    private static (IReadOnlyList<BillingPlan> Plans, DashboardError? Error) PlansOf(ListBillingPlansOutcome outcome) => outcome switch
    {
        IReadOnlyList<BillingPlan> listed => (listed, null),
        ApiFailure failure => ([], DashboardErrorMapper.Map(failure)),
    };
}
