using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Landing;

public sealed class LandingHealthEndpoint(LandingHealthCache cache) : EndpointWithoutRequest<DatastarResponse>
{
    public const string PollRoute = "/_/landing/health";
    public const string TargetId = "landing-health";

    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);

    public override void Configure()
    {
        Get(PollRoute);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken)
    {
        var health = await cache.GetAsync(HttpContext, cancellationToken);
        return DatastarResults.Patch<LandingHealthPill>(
            DashboardResponses.Parameters((nameof(LandingHealthPill.Health), health)),
            $"#{TargetId}",
            DatastarPatchMode.Inner);
    }
}
