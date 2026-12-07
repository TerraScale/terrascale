using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;
using TerraScale.Landing.Pages.Landing.ViewModels;
using TerraScale.Landing.Pages.Landing.Views;
using TerraScale.Ui.Runtime;

namespace TerraScale.Landing.Pages.Landing.Endpoints;

public sealed class LandingHealthEndpoint(LandingHealthCache cache) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get(LandingViewModel.HealthPollRoute);
        AllowAnonymous();
        Tags("Landing");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken)
    {
        var health = await cache.GetAsync(HttpContext, cancellationToken);
        return DatastarResults.Patch<LandingHealthPill>(
            DashboardResponses.Parameters((nameof(LandingHealthPill.Health), health)),
            $"#{LandingViewModel.HealthTargetId}",
            DatastarPatchMode.Inner);
    }
}
