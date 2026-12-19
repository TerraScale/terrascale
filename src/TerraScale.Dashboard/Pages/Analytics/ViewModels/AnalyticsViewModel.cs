using TerraScale.Dashboard.Pages.Analytics.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Analytics.ViewModels;

public sealed class AnalyticsDatabaseList
{
    public DatabaseChoices? Choices { get; set; }

    public DatabaseTarget? Target { get; set; }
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
        var tenant = database is null ? null : DatabaseTargets.TenantOf(view);
        var search = DatabaseTargets.SearchOf(view[DatabaseTargets.SearchQuery]);
        var cursor = DatabaseTargets.CursorOf(view[DatabaseTargets.CursorQuery]);
        var analyticsRange = new AnalyticsRange(range);
        var reuse = trigger is { Kind: DashboardLiveKinds.MetricsFlushed } && known?.Choices is { } cached ? cached : null;
        var reuseTarget = reuse is not null && known?.Target is { } cachedTarget && string.Equals(cachedTarget.Name, database, StringComparison.Ordinal) ? cachedTarget : null;
        var choicesTask = reuse is null ? DatabaseTargets.ChoicesAsync(sdk, projectId, search, cursor, cancellationToken) : null;
        var targetTask = database is not null && reuseTarget is null
            ? DatabaseTargets.ResolveAsync(sdk, projectId, database, tenant, cancellationToken)
            : null;
        var analyticsTask = sdk.Analytics.GetAnalyticsAsync(projectId, analyticsRange, database, cancellationToken);
        await Task.WhenAll(new Task?[] { choicesTask, targetTask, analyticsTask }.OfType<Task>());

        var (analytics, analyticsError) = AnalyticsOf(await analyticsTask);
        var (choices, choicesError) = choicesTask is null ? (reuse!, null) : ChoicesOf(await choicesTask);
        var (target, targetError) = targetTask is null ? (reuseTarget, null) : TargetOf(await targetTask);
        var (summary, summaryError) = analytics is null && database is null
            ? SummaryOf(await sdk.Analytics.GetMetricsSummaryAsync(projectId, analyticsRange, cancellationToken))
            : (null, null);
        if (known is not null)
        {
            known.Choices = choicesError is null ? choices : null;
            known.Target = targetError is null ? target : null;
        }

        var now = timeProvider.GetUtcNow();
        return new AnalyticsTabModel(
            projectId,
            range,
            database,
            AnalyticsRoutes.SortOf(view),
            choices,
            analytics,
            analyticsError,
            summary,
            summaryError,
            targetError ?? choicesError,
            ConsoleActions.LiveLabel(trigger, now))
        {
            Target = target,
            Tenant = target?.TenantId ?? tenant,
            LoadedAt = now,
        };
    }

    private static (DatabaseChoices Choices, DashboardError? Error) ChoicesOf(DatabaseChoicesOutcome outcome) => outcome switch
    {
        DatabaseChoices choices => (choices, null),
        ApiFailure failure => (DatabaseChoices.Empty, DashboardErrorMapper.Map(failure) with { Title = "Databases unavailable" }),
    };

    private static (DatabaseTarget? Target, DashboardError? Error) TargetOf(DatabaseTargetOutcome outcome) => outcome switch
    {
        DatabaseTarget target => (target, null),
        DatabaseMissing missing => (null, DatabaseTargets.MissingError(missing)),
        ApiFailure failure => (null, DashboardErrorMapper.Map(failure) with { Title = "Database unavailable" }),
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
