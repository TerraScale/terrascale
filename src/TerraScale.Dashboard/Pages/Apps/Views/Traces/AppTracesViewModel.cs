using TerraScale.Dashboard.Pages.Apps.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Apps.Views.Traces;

public static class AppTracesViewModel
{
    private const int DefaultListLimit = 50;

    public static async ValueTask<AppTracesSectionModel> LoadAsync(AppSectionContext context, CancellationToken cancellationToken)
    {
        var traceId = AppTracesRoutes.ParseTraceId(context.View[AppTracesRoutes.TraceQuery]);
        if (traceId is not null)
        {
            var waterfall = await LoadWaterfallAsync(context, traceId, cancellationToken);
            return new AppTracesSectionModel(Waterfall: waterfall);
        }

        var list = await LoadListAsync(context, cancellationToken);
        return new AppTracesSectionModel(List: list);
    }

    public static async ValueTask<AppTracesListModel> LoadListAsync(AppSectionContext context, CancellationToken cancellationToken)
    {
        var view = context.View;
        var filters = new AppTracesListFilters(
            AppTracesRoutes.ParseRange(view[AppTracesRoutes.RangeQuery]),
            AppTracesRoutes.ParseSort(view[AppTracesRoutes.SortQuery]),
            AppTracesRoutes.ParseRoute(view[AppTracesRoutes.RouteQuery]),
            AppTracesRoutes.ParseStatus(view[AppTracesRoutes.StatusQuery]),
            AppTracesRoutes.ParseNonNegativeLong(view[AppTracesRoutes.MinDurationQuery]),
            AppTracesRoutes.ParseNonNegativeLong(view[AppTracesRoutes.MaxDurationQuery]),
            await AppTenantFilter.LoadAsync(context, cancellationToken));

        var retryUrl = AppTracesRoutes.ListUrl(
            context.ProjectId,
            context.App.Name,
            filters.Range,
            filters.Sort,
            filters.Route,
            filters.Status,
            filters.MinDurationMs,
            filters.MaxDurationMs,
            filters.Tenant?.Id);

        var sdkFilter = new AppTraceListFilter(
            Range: filters.Range,
            Route: filters.Route,
            Status: filters.Status,
            MinDurationMs: filters.MinDurationMs,
            MaxDurationMs: filters.MaxDurationMs,
            TenantId: filters.Tenant?.Id,
            Sort: filters.Sort,
            Limit: DefaultListLimit);

        return await context.Client.Apps.ListTracesAsync(context.ProjectId, context.App.Name, sdkFilter, cancellationToken) switch
        {
            AppTraceListResponse response => new AppTracesListModel(
                context.ProjectId,
                context.App.Name,
                context.Now,
                context.PageUrl,
                retryUrl,
                filters,
                response),
            ApiFailure failure => new AppTracesListModel(
                context.ProjectId,
                context.App.Name,
                context.Now,
                context.PageUrl,
                retryUrl,
                filters,
                null,
                DashboardErrorMapper.Map(failure)),
        };
    }

    public static async ValueTask<AppTraceWaterfallModel> LoadWaterfallAsync(
        AppSectionContext context,
        string traceId,
        CancellationToken cancellationToken)
    {
        var range = AppTracesRoutes.ParseRange(context.View[AppTracesRoutes.RangeQuery]);
        var retryUrl = AppTracesRoutes.DetailUrl(context.ProjectId, context.App.Name, traceId, range);

        return await context.Client.Apps.GetTraceAsync(context.ProjectId, context.App.Name, traceId, cancellationToken) switch
        {
            AppTraceWaterfallResponse response => new AppTraceWaterfallModel(
                context.ProjectId,
                context.App.Name,
                traceId,
                range,
                context.Now,
                context.PageUrl,
                retryUrl,
                response),
            ApiFailure failure => new AppTraceWaterfallModel(
                context.ProjectId,
                context.App.Name,
                traceId,
                range,
                context.Now,
                context.PageUrl,
                retryUrl,
                null,
                DashboardErrorMapper.Map(failure)),
        };
    }
}
