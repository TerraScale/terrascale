using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Razor;

namespace TerraScale.Dashboard.Pages.Landing;

public sealed class LandingEndpoint(DashboardSdkFactory sdk, DashboardSession session, DashboardOptions options, TimeProvider timeProvider)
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
        var discoveryTask = client.Discovery.GetDiscoveryAsync(cancellationToken);
        var plansTask = client.Billing.ListPlansAsync(cancellationToken);
        var signedIn = await session.ResolveAsync(HttpContext, cancellationToken) switch
        {
            DashboardUser => true,
            DashboardAnonymous => false,
            DashboardUnavailable => false,
        };
        var health = LandingHealth.From(await discoveryTask, options, timeProvider.GetUtcNow());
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
