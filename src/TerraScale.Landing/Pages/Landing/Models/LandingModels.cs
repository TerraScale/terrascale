using System.Globalization;
using TerraScale.Landing.Pages.Landing.ViewModels;
using TerraScale.Ui.Runtime;

namespace TerraScale.Landing.Pages.Landing.Models;

public sealed record LandingHealth(int Regions, int Healthy, string Region, string Node, string? Problem, DateTimeOffset CheckedAt)
{
    public string Tone => Problem is not null || Healthy == 0
        ? DashboardTones.Danger
        : Healthy < Regions ? DashboardTones.Warn : DashboardTones.Ok;

    public string Label => Problem ?? $"{Healthy}/{Regions} regions healthy";

    public static LandingHealth From(GetDiscoveryOutcome outcome, DashboardOptions options, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(options);
        return outcome switch
        {
            DiscoveryResponse discovery => new LandingHealth(
                discovery.Regions.Count,
                discovery.Regions.Count(static region => region.IsHealthy),
                discovery.Region,
                discovery.Node,
                null,
                now),
            ApiFailure failure => new LandingHealth(0, 0, options.Region, options.Node, DashboardErrorMapper.Map(failure).Title, now),
        };
    }
}

public sealed record LandingFeature(string Icon, string Title, string Body);

public sealed record LandingPageModel(
    DashboardOptions Options,
    bool SignedIn,
    LandingHealth Health,
    IReadOnlyList<BillingPlan> Plans,
    DashboardError? PlansError)
{
    public string DotnetSnippet => LandingSnippets.Dotnet(Options.PublicUri);

    public string TypeScriptSnippet => LandingSnippets.TypeScript(Options.PublicUri);

    public bool HasFreePlan => Plans.Any(static plan => plan.MonthlyPriceCents == 0);

    public string? StartingPrice => Plans.MinBy(static plan => plan.MonthlyPriceCents) is { } first
        ? DashboardFormat.MonthlyPrice(first.MonthlyPriceCents, first.Currency)
        : null;

    public string PlanUrl(BillingPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (!SignedIn && plan.MonthlyPriceCents == 0)
        {
            return DashboardUrls.Register;
        }

        var billing = $"{DashboardTabs.PageUrl("billing", null)}#billing-plan-{Uri.EscapeDataString(plan.Slug)}";
        return SignedIn ? billing : DashboardUrls.WithNext(DashboardUrls.Register, billing);
    }

    public static string Limit(int value, string singular, string plural) =>
        value < 0 ? $"Unlimited {plural}" : $"{value.ToString(CultureInfo.InvariantCulture)} {(value == 1 ? singular : plural)}";
}
