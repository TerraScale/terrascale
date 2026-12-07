using TerraScale.Endpoints;
using TerraScale.Endpoints.Razor;
using TerraScale.Landing.Pages.Landing.ViewModels;
using TerraScale.Landing.Pages.Landing.Views;
using TerraScale.Ui.Runtime;

namespace TerraScale.Landing.Pages.Landing.Endpoints;

public sealed class LandingEndpoint(LandingViewModel viewModel) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/");
        AllowAnonymous();
        Tags("Landing");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var model = await viewModel.LoadAsync(HttpContext, cancellationToken);
        HttpContext.Response.Headers.CacheControl = "no-cache";
        return RazorResults.Page<LandingPage>(DashboardResponses.Parameters((nameof(LandingPage.Model), model)));
    }
}
