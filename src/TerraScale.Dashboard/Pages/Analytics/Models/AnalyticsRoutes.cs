using System.Globalization;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Analytics.Models;

public static class AnalyticsRoutes
{
    public const string Key = "analytics";
    public const string RangeQuery = "range";
    public const string DatabaseQuery = "db";
    public const string AllDatabases = "*";

    public static readonly IReadOnlyList<string> Ranges = ["1h", "24h", "7d", "30d"];

    private static readonly HashSet<string> Kinds = new(StringComparer.Ordinal)
    {
        DashboardLiveKinds.MetricsFlushed,
        DashboardLiveKinds.DocumentInsert,
        DashboardLiveKinds.DocumentUpdate,
        DashboardLiveKinds.DocumentDelete,
        DashboardLiveKinds.FileUploaded,
        DashboardLiveKinds.FileDeleted,
        DashboardLiveKinds.DatabaseDeleted,
    };

    public static bool Relevant(DashboardLiveEvent live)
    {
        ArgumentNullException.ThrowIfNull(live);
        return Kinds.Contains(live.Kind);
    }

    public static string PageUrl(string projectId, string range, string? database) =>
        WorkspaceExpressions.WithQuery(
            DashboardTabs.PageUrl(Key, projectId),
            (RangeQuery, range == Ranges[0] ? null : range),
            (DatabaseQuery, database));

    public static string RangeOf(WorkspaceView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return view[RangeQuery] is { Length: > 0 } requested && Ranges.Contains(requested, StringComparer.Ordinal) ? requested : Ranges[0];
    }

    public static string? DatabaseOf(WorkspaceView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return view[DatabaseQuery] is { Length: > 0 } selected && selected != AllDatabases ? selected : null;
    }

    public static string BucketLabel(DateTimeOffset start, string range) =>
        start.ToUniversalTime().ToString(range is "7d" or "30d" ? "MM-dd" : "HH:mm", CultureInfo.InvariantCulture);

    public static string Milliseconds(double value) => string.Create(CultureInfo.InvariantCulture, $"{value:0.#} ms");
}
