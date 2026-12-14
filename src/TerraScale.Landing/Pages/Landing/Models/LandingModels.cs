using TerraScale.Landing.Pages.Landing.ViewModels;
using TerraScale.Ui.Runtime;

namespace TerraScale.Landing.Pages.Landing.Models;

public sealed record LandingPageModel(
    Uri PublicUri,
    bool SignedIn,
    ServiceStatus Health,
    IReadOnlyList<BillingPlan> Plans,
    DashboardError? PlansError)
{
    public IReadOnlyList<DocsCodeTab> SdkTabs => LandingSnippets.AllTabs(PublicUri);

    public IReadOnlyList<BillingPlan> OrderedPlans => [.. Plans.OrderBy(static plan => plan.MonthlyPriceCents)];

    public string PrimaryHref => SignedIn ? DashboardUrls.AppHome : DashboardUrls.Register;

    public string PrimaryLabel => SignedIn ? "Open console" : "Create free account";

    public string BillingHref => SignedIn
        ? DashboardTabs.PageUrl("billing", null)
        : DashboardUrls.WithNext(DashboardUrls.Register, DashboardTabs.PageUrl("billing", null));

    public string ReadinessCommand => $"curl -fsS -o /dev/null -w '%{{http_code}}\\n' \"{PublicUri.GetLeftPart(UriPartial.Authority)}/ready\"";
}
