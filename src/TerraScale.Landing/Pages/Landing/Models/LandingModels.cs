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

    public string StartingPrice => Plans.Count == 0
        ? "Free"
        : DashboardFormat.MonthlyPrice(Plans.Min(static plan => plan.MonthlyPriceCents), Plans[0].Currency);

    public static string Limit(int value, string singular, string plural) =>
        value < 0 ? $"Unlimited {plural}" : $"{value.ToString(CultureInfo.InvariantCulture)} {(value == 1 ? singular : plural)}";
}
