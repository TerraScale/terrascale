using TerraScale.Dashboard.Pages.Analytics.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Analytics.ViewModels;

public sealed class AnalyticsDatabaseList
{
    public IReadOnlyList<DatabaseInfo>? Databases { get; set; }
}

public sealed class AnalyticsViewModel(TimeProvider timeProvider)
{
    public async ValueTask<AnalyticsTabModel> LoadAsync(
        TerraScaleClient sdk,
        string projectId,
        WorkspaceView view,
        DashboardLiveEvent? trigger,
        AnalyticsDatabaseList? known,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(view);
        var range = AnalyticsRoutes.RangeOf(view);
        var database = AnalyticsRoutes.DatabaseOf(view);
        var analyticsRange = new AnalyticsRange(range);
        var reuse = known?.Databases is { } cached && trigger is { Kind: not DashboardLiveKinds.DatabaseDeleted } ? cached : null;
        var databasesTask = reuse is null ? PagedListing.DatabasesAsync(sdk, projectId, cancellationToken) : null;
        var analyticsTask = sdk.Analytics.GetAnalyticsAsync(projectId, analyticsRange, database, cancellationToken);
        var summaryTask = database is null ? sdk.Analytics.GetMetricsSummaryAsync(projectId, analyticsRange, cancellationToken) : null;
        await Task.WhenAll(new Task?[] { databasesTask, analyticsTask, summaryTask }.OfType<Task>());
        var (databases, databasesError) = databasesTask is null ? (reuse!, null) : DatabasesOf(await databasesTask);
        var (analytics, analyticsError) = AnalyticsOf(await analyticsTask);
        var (summary, summaryError) = summaryTask is null ? (null, null) : SummaryOf(await summaryTask);
        if (known is not null && databasesError is null)
        {
            known.Databases = databases;
        }

        return new AnalyticsTabModel(
            projectId,
            range,
            database,
            databases,
            analytics,
            analyticsError,
            summary,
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
