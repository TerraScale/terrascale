using TerraScale.Dashboard.Pages.Analytics.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Analytics.ViewModels;

public sealed class AnalyticsViewModel(TimeProvider timeProvider)
{
    public async ValueTask<AnalyticsTabModel> LoadAsync(
        TerraScaleClient sdk,
        string projectId,
        WorkspaceView view,
        DashboardLiveEvent? trigger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(view);
        var range = AnalyticsRoutes.RangeOf(view);
        var database = AnalyticsRoutes.DatabaseOf(view);
        var analyticsRange = new AnalyticsRange(range);
        var databasesTask = PagedListing.DatabasesAsync(sdk, projectId, cancellationToken);
        var analyticsTask = sdk.Analytics.GetAnalyticsAsync(projectId, analyticsRange, database, cancellationToken);
        var summaryTask = sdk.Analytics.GetMetricsSummaryAsync(projectId, analyticsRange, cancellationToken);
        await Task.WhenAll(databasesTask, analyticsTask, summaryTask);
        var (databases, databasesError) = DatabasesOf(await databasesTask);
        var (analytics, analyticsError) = AnalyticsOf(await analyticsTask);
        var (summary, summaryError) = SummaryOf(await summaryTask);
        return new AnalyticsTabModel(
            projectId,
            range,
            database,
            databases,
            analytics,
            analyticsError,
            database is null ? summary : null,
            summaryError,
            databasesError,
            ConsoleActions.LiveLabel(trigger, timeProvider.GetUtcNow()));
    }

    private static (IReadOnlyList<DatabaseInfo> Databases, DashboardError? Error) DatabasesOf(PagedListingOutcome<DatabaseInfo> outcome) => outcome switch
    {
        IReadOnlyList<DatabaseInfo> items => ([.. items.OrderBy(static database => database.Name, StringComparer.Ordinal)], null),
        ApiFailure failure => ([], DashboardErrorMapper.Map(failure) with { Title = "Databases unavailable" }),
    };

    private static (ProjectAnalytics? Analytics, DashboardError? Error) AnalyticsOf(GetAnalyticsOutcome outcome) => outcome switch
    {
        ProjectAnalytics analytics => (analytics, null),
        ApiFailure failure => (null, DashboardErrorMapper.Map(failure)),
    };

    private static (MetricsSummary? Summary, DashboardError? Error) SummaryOf(GetMetricsSummaryOutcome outcome) => outcome switch
    {
        MetricsSummary summary => (summary, null),
        ApiFailure failure => (null, DashboardErrorMapper.Map(failure)),
    };
}
