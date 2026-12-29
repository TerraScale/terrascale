using TerraScale.Dashboard.Pages.Apps.Models;

namespace TerraScale.Dashboard.Pages.Apps.Views.Issues;

public sealed class AppIssuesSectionProvider : IAppSectionProvider
{
    public AppSection Section => AppSection.Issues;

    public async ValueTask<AppSectionRender> LoadAsync(AppSectionContext context, CancellationToken cancellationToken)
    {
        var model = await AppIssuesViewModel.LoadAsync(context, cancellationToken);
        return new AppSectionRender(
            typeof(AppIssuesView),
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [nameof(AppIssuesView.Model)] = model,
            });
    }
}

public sealed class ProjectIssuesPanelProvider : IAppListPanelProvider
{
    public AppsListPanel Panel => AppsListPanel.Issues;

    public async ValueTask<AppSectionRender> LoadAsync(AppListPanelContext context, CancellationToken cancellationToken)
    {
        var model = await AppIssuesViewModel.LoadProjectIssuesAsync(
            context.Client,
            context.ProjectId,
            initialProject: null,
            context.View,
            context.Now,
            hostingEnabled: true,
            cancellationToken);
        return new AppSectionRender(
            typeof(ProjectIssuesView),
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [nameof(ProjectIssuesView.Model)] = model,
            });
    }
}
