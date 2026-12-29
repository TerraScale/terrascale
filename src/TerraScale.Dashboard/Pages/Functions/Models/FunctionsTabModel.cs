using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Functions.Models;

public sealed record FunctionsListFilter(string Query, FunctionHealth? Health, FunctionTriggerKind? Trigger, string Database = "")
{
    public static FunctionsListFilter None { get; } = new(string.Empty, null, null);

    public bool IsActive => Query.Length > 0 || Health is not null || Trigger is not null || Database.Length > 0;
}

public sealed record FunctionsListModel(
    string ProjectId,
    bool CanDeploy,
    bool CanManage,
    IReadOnlyList<FunctionSummary> Functions,
    string? NextCursor,
    FunctionsListFilter Filter,
    DashboardError? Error = null,
    string? Cursor = null)
{
    public IReadOnlyList<string> MissingRegions { get; init; } = [];

    public const string CreateDrawerId = "functions-create-drawer";
    public const string CreateFormId = "functions-create-form";

    public string PageUrl => PageAt(Cursor);

    public string RefreshUrl => WorkspaceExpressions.WithQuery(DashboardTabs.FragmentUrl(FunctionsRoutes.Key, ProjectId), FilterQuery(Cursor));

    public string PageAt(string? cursor) => WorkspaceExpressions.WithQuery(FunctionsRoutes.ListUrl(ProjectId), FilterQuery(cursor));

    private (string Name, string? Value)[] FilterQuery(string? cursor) =>
        [("q", Filter.Query), ("health", FunctionsQuery.Key(Filter.Health)), ("trigger", FunctionsQuery.Key(Filter.Trigger)),
         (FunctionsRoutes.DatabaseQuery, Filter.Database), ("cursor", cursor)];

    public string CreateUrl => FunctionsRoutes.ActionUrl(ProjectId, FunctionsRoutes.CreateAction);

    public long Invocations24h => Functions.Sum(static function => function.Invocations24h);

    public long Errors24h => Functions.Sum(static function => function.Errors24h);

    public int Failing => Functions.Count(static function => function.Health == FunctionHealth.Failing);
}

public sealed record FunctionPageModel(
    string ProjectId,
    string Name,
    FunctionsView View,
    string Environment,
    bool CanDeploy,
    bool CanManage,
    bool CanInvoke,
    FunctionDetail? Function,
    FunctionsViewData Data,
    DashboardError? Error = null)
{
    public string? RetryUrl { get; init; }

    public string Url(FunctionsView view, params ReadOnlySpan<(string Name, string? Value)> extra) =>
        FunctionsRoutes.FunctionUrl(ProjectId, Name, view, Environment, extra);

    public string ActionUrl(string action) => FunctionsRoutes.ActionUrl(ProjectId, action);

    public IReadOnlyList<string> MissingRegions => [.. (Function?.MissingRegions ?? []).Union(Data switch
    {
        OverviewData overview => overview.MissingRegions,
        InvocationsData invocations => invocations.MissingRegions,
        MetricsData metrics => metrics.Metrics.MissingRegions,
        NoViewData or ViewFailed or CodeData or TestData or VersionsData or SettingsData => [],
    }).Order(StringComparer.Ordinal)];

    public FunctionEnvironmentState? EnvironmentState =>
        Function?.Environments.FirstOrDefault(state => string.Equals(state.Environment, Environment, StringComparison.Ordinal));
}

public readonly union FunctionsViewData(NoViewData, ViewFailed, OverviewData, CodeData, TestData, InvocationsData, MetricsData, VersionsData, SettingsData);

public sealed record NoViewData
{
    public static NoViewData Instance { get; } = new();
}

public sealed record ViewFailed(DashboardError Error);

public sealed record OverviewData(IReadOnlyList<FunctionIssue> Issues, IReadOnlyList<FunctionInvocationSummary> Failures, FunctionMetricsTotals? Totals, IReadOnlyList<string> MissingRegions);

public sealed record CodeData(FunctionVersionSummary? Version, FunctionSources? Sources, DashboardError? SourcesError);

public sealed record TestData(FunctionVersionSummary? Version, IReadOnlyList<string> Handlers, string Handler, string Event);

public sealed record InvocationsData(
    IReadOnlyList<FunctionInvocationSummary> Items,
    string? NextCursor,
    FunctionInvocationFilter Filter,
    FunctionInvocationDetail? Selected,
    DashboardError? SelectedError,
    string Cursor,
    IReadOnlyList<string> MissingRegions);

public sealed record MetricsData(FunctionMetricsRange Range, FunctionMetrics Metrics);

public sealed record VersionsData(IReadOnlyList<FunctionVersionSummary> Versions, string? NextCursor, FunctionVersionDetail? Selected, string Cursor);

public sealed record SettingsData(IReadOnlyList<string> Databases, DashboardError? DatabasesError);
