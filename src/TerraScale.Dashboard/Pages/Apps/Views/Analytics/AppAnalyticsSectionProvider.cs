using TerraScale.Dashboard.Pages.Apps.Models;

namespace TerraScale.Dashboard.Pages.Apps.Views.Analytics;

public sealed class AppAnalyticsSectionProvider : IAppSectionProvider
{
    public AppSection Section => AppSection.Analytics;

    public async ValueTask<AppSectionRender> LoadAsync(AppSectionContext context, CancellationToken cancellationToken)
    {
        var model = await AppAnalyticsViewModel.LoadAsync(context, cancellationToken);
        return new AppSectionRender(
            typeof(AppAnalyticsView),
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [nameof(AppAnalyticsView.Model)] = model,
            });
    }
}
