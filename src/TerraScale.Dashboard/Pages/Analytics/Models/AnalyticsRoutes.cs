using System.Globalization;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Analytics.Models;

public static class AnalyticsRoutes
{
    public const string Key = DashboardTabs.MetricsKey;
    public const string RangeQuery = "range";
    public const string DatabaseQuery = "db";
    public const string AllDatabases = "*";
    public const string SortQuery = "sort";
    public const string ByRequests = "requests";
    public const string ByErrors = "errors";

    public static readonly IReadOnlyList<(string Value, string Label)> Rankings = [
        (ByRequests, "Most requests"),
        (ByErrors, "Most errors"),
        ("rate", "Highest error rate"),
        ("p95", "Slowest p95"),
        ("bytes", "Most bytes out"),
    ];

    public const string DefaultRange = "24h";

    public static readonly IReadOnlyList<string> Ranges = ["1h", "24h", "7d", "30d"];

    private static readonly HashSet<string> Kinds = new(StringComparer.Ordinal)
    {
        DashboardLiveKinds.MetricsFlushed,
        DashboardLiveKinds.DatabaseDeleted,
    };

    public static bool Relevant(DashboardLiveEvent live)
    {
        ArgumentNullException.ThrowIfNull(live);
        return Kinds.Contains(live.Kind) || (live.Kind is DashboardLiveKinds.SystemChange && live.Collection is "databases");
    }

    public static string PageUrl(
        string projectId,
        string range,
        string? database,
        string sort,
        string? tenant = null,
        string? search = null,
        string? cursor = null) =>
        WorkspaceExpressions.WithQuery(
            DashboardTabs.PageUrl(Key, projectId),
            (RangeQuery, range == DefaultRange ? null : range),
            (DatabaseQuery, database),
            (DatabaseTargets.TenantQuery, database is null ? null : tenant),
            (SortQuery, sort == ByRequests ? null : sort),
            (DatabaseTargets.SearchQuery, search is { Length: > 0 } ? search : null),
            (DatabaseTargets.CursorQuery, cursor));

    public static string SortOf(WorkspaceView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        var requested = view[SortQuery];
        return Rankings.Any(item => item.Value == requested) ? requested : ByRequests;
    }

    public static string RangeOf(WorkspaceView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return view[RangeQuery] is { Length: > 0 } requested && Ranges.Contains(requested, StringComparer.Ordinal)
            ? requested
            : DefaultRange;
    }

    public static string? DatabaseOf(WorkspaceView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return view[DatabaseQuery] is { Length: > 0 } selected && selected != AllDatabases && SchemaForms.IsName(selected) ? selected : null;
    }

    public static string ErrorTone(long errors, long serverErrors) => (errors, serverErrors) switch
    {
        (_, > 0) => DashboardTones.Danger,
        ( > 0, _) => DashboardTones.Warn,
        _ => DashboardTones.Muted,
    };

    public static string ErrorRate(double rate) => rate is > 0 and < 0.0001
        ? "<0.01%"
        : rate.ToString("0.##%", CultureInfo.InvariantCulture);

    public static string Milliseconds(double value) => value switch
    {
        <= 0d => "0 ms",
        < 10d => string.Create(CultureInfo.InvariantCulture, $"{value:0.##} ms"),
        < 100d => string.Create(CultureInfo.InvariantCulture, $"{value:0.#} ms"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{Math.Round(value):0} ms"),
    };
}
