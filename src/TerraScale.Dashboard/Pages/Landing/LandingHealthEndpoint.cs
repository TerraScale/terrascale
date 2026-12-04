using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;

namespace TerraScale.Dashboard.Pages.Landing;

public sealed class LandingHealthEndpoint(DashboardSdkFactory sdk, DashboardOptions options, DashboardLiveFeed live, TimeProvider timeProvider)
    : EndpointWithoutRequest<IResult>
{
    public const string StreamRoute = "/_/landing/health";
    public const string TargetId = "landing-health";

    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    public override void Configure()
    {
        Get(StreamRoute);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var client = sdk.Anonymous(HttpContext);
        return ValueTask.FromResult<IResult>(live.Periodic(Interval, async (writer, _, ct) =>
        {
            var health = LandingHealth.From(await client.Discovery.GetDiscoveryAsync(ct), options, timeProvider.GetUtcNow());
            await writer.PatchComponentAsync<LandingHealthPill>(
                DashboardResponses.Parameters((nameof(LandingHealthPill.Health), health)),
                $"#{TargetId}",
                Endpoints.Datastar.DatastarPatchMode.Inner,
                ct);
        }));
    }
}
