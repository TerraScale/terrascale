using TerraScale.Dashboard.Pages.Apps.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Apps.Views.Logs;

public sealed class AppLogsSectionProvider : IAppSectionProvider
{
    public AppSection Section => AppSection.Logs;

    public async ValueTask<AppSectionRender> LoadAsync(AppSectionContext context, CancellationToken cancellationToken)
    {
        var model = await AppLogsViewModel.LoadAsync(context, cancellationToken);
        return new AppSectionRender(
            typeof(AppLogsView),
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [nameof(AppLogsView.Model)] = model,
            });
    }
}

public static class AppLogsViewModel
{
    public static async ValueTask<AppLogsModel> LoadAsync(AppSectionContext context, CancellationToken cancellationToken)
    {
        var level = AppLogsRoutes.ParseLevel(context.View[AppLogsRoutes.LevelQuery]);
        var kind = AppLogsRoutes.ParseKind(context.View[AppLogsRoutes.KindQuery]);
        var cursor = NullIfBlank(context.View[AppLogsRoutes.CursorQuery]);
        var selectedRequest = NullIfBlank(context.View[AppLogsRoutes.RequestQuery]);

        if (!context.CanManage)
        {
            return new AppLogsModel(
                context.ProjectId,
                context.App.Name,
                context.PageUrl,
                CanManage: false,
                context.Now,
                level,
                kind,
                cursor,
                selectedRequest,
                [],
                null,
                false,
                false,
                0,
                [],
                []);
        }

        var tenant = await AppTenantFilter.LoadAsync(context, cancellationToken);
        var filter = new AppLogFilter
        {
            TenantId = tenant?.Id,
            Limit = AppLogsRoutes.DefaultLimit,
            Cursor = cursor,
            Level = level,
            Kind = kind,
        };

        return await context.Client.Apps.GetLogsAsync(context.ProjectId, context.App.Name, filter, cancellationToken) switch
        {
            AppLogsResponse page => new AppLogsModel(
                context.ProjectId,
                context.App.Name,
                context.PageUrl,
                CanManage: true,
                context.Now,
                level,
                kind,
                cursor,
                selectedRequest,
                [.. page.Items.Select(AppLogRow.FromItem)],
                page.NextCursor,
                page.HasMore,
                page.Gap,
                page.Missed,
                page.Servers,
                page.UnavailableServers) { Tenant = tenant },
            ApiFailure failure => new AppLogsModel(
                context.ProjectId,
                context.App.Name,
                context.PageUrl,
                CanManage: true,
                context.Now,
                level,
                kind,
                cursor,
                selectedRequest,
                [],
                null,
                false,
                false,
                0,
                [],
                [],
                DashboardErrorMapper.Map(failure)) { Tenant = tenant },
        };
    }

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
