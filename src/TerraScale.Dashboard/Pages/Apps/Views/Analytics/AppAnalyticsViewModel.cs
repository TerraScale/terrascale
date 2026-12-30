using TerraScale.Dashboard.Pages.Apps.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Apps.Views.Analytics;

public static class AppAnalyticsViewModel
{
    public static async ValueTask<AppAnalyticsModel> LoadAsync(AppSectionContext context, CancellationToken cancellationToken)
    {
        var view = context.View;
        var range = AppAnalyticsRoutes.ParseRange(view[AppAnalyticsRoutes.RangeQuery]);
        var funnelDay = AppAnalyticsRoutes.ParseDay(view[AppAnalyticsRoutes.FunnelDayQuery], context.Now);
        var rawSteps = view[AppAnalyticsRoutes.FunnelStepsQuery].Trim();
        var steps = AppAnalyticsRoutes.ParseFunnelSteps(rawSteps);
        var flags = AppAnalyticsRoutes.ReadFlags(context.App);

        var retryUrl = AppAnalyticsRoutes.PageUrl(
            context.ProjectId,
            context.App.Name,
            range,
            steps.Count > 0 ? funnelDay : null,
            steps.Count > 0 ? rawSteps : null);

        var analyticsTask = context.Client.Apps.GetAnalyticsAsync(context.ProjectId, context.App.Name, range, null, null, cancellationToken);
        Task<AppAnalyticsFunnelOutcome>? funnelTask = steps.Count > 0
            ? context.Client.Apps.GetAnalyticsFunnelAsync(context.ProjectId, context.App.Name, funnelDay, steps, cancellationToken)
            : null;

        await Task.WhenAll(new Task?[] { analyticsTask, funnelTask }.OfType<Task>());

        AppAnalyticsResponse? analytics = null;
        DashboardError? analyticsError = null;
        switch (await analyticsTask)
        {
            case AppAnalyticsResponse response:
                analytics = response;
                break;
            case ApiFailure failure:
                analyticsError = DashboardErrorMapper.Map(failure);
                break;
        }

        AppAnalyticsFunnelResponse? funnel = null;
        DashboardError? funnelError = null;
        if (funnelTask is not null)
        {
            switch (await funnelTask)
            {
                case AppAnalyticsFunnelResponse f:
                    funnel = f;
                    break;
                case ApiFailure failure:
                    funnelError = DashboardErrorMapper.Map(failure);
                    break;
            }
        }

        return new AppAnalyticsModel(
            context.ProjectId,
            context.App.Name,
            range,
            funnelDay,
            rawSteps,
            steps,
            flags,
            context.Now,
            context.PageUrl,
            retryUrl,
            analytics,
            funnel,
            analyticsError,
            funnelError);
    }
}
