using System.Globalization;
using TerraScale.Landing.Pages.Landing.ViewModels;
using TerraScale.Ui.Runtime;

namespace TerraScale.Landing.Pages.Landing.Models;

public sealed record LandingFeature(string Icon, string Title, string Body);

public sealed record LandingPageModel(
    Uri PublicUri,
    bool SignedIn,
    ServiceStatus Health,
    IReadOnlyList<BillingPlan> Plans,
    DashboardError? PlansError)
{
    public string DotnetSnippet => LandingSnippets.Dotnet(PublicUri);

    public string TypeScriptSnippet => LandingSnippets.TypeScript(PublicUri);

    public string GoSnippet => LandingSnippets.Go(PublicUri);

    public string RustSnippet => LandingSnippets.Rust(PublicUri);

    public string StartingPrice => Plans.Count == 0
        ? "Free"
        : DashboardFormat.MonthlyPrice(Plans.Min(static plan => plan.MonthlyPriceCents), Plans[0].Currency);

    public static string Limit(int value, string singular, string plural) =>
        value < 0 ? $"Unlimited {plural}" : $"{value.ToString(CultureInfo.InvariantCulture)} {(value == 1 ? singular : plural)}";
}
