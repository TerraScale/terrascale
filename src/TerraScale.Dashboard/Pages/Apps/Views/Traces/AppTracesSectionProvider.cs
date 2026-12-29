using TerraScale.Dashboard.Pages.Apps.Models;

namespace TerraScale.Dashboard.Pages.Apps.Views.Traces;

public sealed class AppTracesSectionProvider : IAppSectionProvider
{
    public AppSection Section => AppSection.Traces;

    public async ValueTask<AppSectionRender> LoadAsync(AppSectionContext context, CancellationToken cancellationToken)
    {
        var model = await AppTracesViewModel.LoadAsync(context, cancellationToken);
        return new AppSectionRender(
            typeof(AppTracesView),
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [nameof(AppTracesView.Model)] = model,
            });
    }
}
