using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Landing;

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
