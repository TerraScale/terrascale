using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Queues.Models;

public static class QueuesRoutes
{
    public const string Key = DashboardTabs.QueuesKey;
    public const string DatabaseField = "db";
    public const string QueueField = "queue";
    public const string TabField = "tab";
    public const string StateField = "state";
    public const string MessageField = "message";
    public const string RangeField = "range";
    public const string SearchField = "q";
    public const string SortField = "sort";
    public const string CursorField = "cursor";
    public const string TenantField = "tenant";
    public const string DefaultRange = "24h";
    public const string DefaultTab = "overview";
    public const string MessagesTab = "messages";
    public const string DeadTab = "dead";
    public const string SettingsTab = "settings";
    public const string TopicsTab = "topics";
    public const string CodeTab = "code";
    public const int PageSize = 50;

    public const string NewSlideOverId = "queues-new-slideover";
    public const string SendSlideOverId = "queues-send-slideover";
    public const string NewFormId = "queues-new-form";
    public const string SendFormId = "queues-send-form";
    public const string SettingsFormId = "queues-settings-form";
    public const string ReplayAllModalId = "queues-replay-all-modal";
    public const string PurgeModalId = "queues-purge-modal";
    public const string FollowSlideOverId = "queues-follow-slideover";
    public const string FollowFormId = "queues-follow-form";
    public const string PublishSlideOverId = "queues-publish-slideover";
    public const string PublishFormId = "queues-publish-form";
    public const string DeleteModalId = "queues-delete-modal";

    public const string FragmentPath = "/app/_/tabs/queues";
    public const string StreamPath = "/app/_/stream/queues";

    public static IReadOnlyList<string> Ranges { get; } = ["1h", "24h", "7d", "30d"];

    public static IReadOnlyList<(string Key, string Label)> QueueTabs { get; } =
    [
        (DefaultTab, "Overview"),
        (MessagesTab, "Messages"),
        (DeadTab, "Dead letters"),
        (TopicsTab, "Topics"),
        (SettingsTab, "Settings"),
        (CodeTab, "Code"),
    ];

    public static IReadOnlyList<(string Key, string Label)> Sorts { get; } =
    [
        ("problems", "Problems first"),
        ("depth", "Depth"),
        ("throughput", "Throughput"),
        ("failures", "Failures"),
        ("name", "Name"),
    ];

    public static string RangeOf(string? raw) =>
        raw is { Length: > 0 } && Ranges.Contains(raw, StringComparer.Ordinal) ? raw : DefaultRange;

    public static string TabOf(string? raw) =>
        raw is MessagesTab or DeadTab or TopicsTab or SettingsTab or CodeTab ? raw : DefaultTab;

    public static string SortOf(string? raw) =>
        raw is "depth" or "throughput" or "failures" or "name" ? raw : "problems";

    public static string ProjectUrl(
        string projectId,
        string? database = null,
        string? range = null,
        string? search = null,
        string? sort = null,
        string? cursor = null) =>
        WorkspaceExpressions.WithQuery(
            DashboardTabs.PageUrl(Key, projectId),
            (DatabaseField, database),
            (RangeField, range is { Length: > 0 } and not DefaultRange ? range : null),
            (SearchField, search),
            (SortField, sort is { Length: > 0 } and not "problems" ? sort : null),
            (CursorField, cursor));

    public static string QueueUrl(
        string projectId,
        string database,
        string queue,
        string? tab = null,
        string? state = null,
        string? message = null,
        string? range = null,
        string? cursor = null) =>
        WorkspaceExpressions.WithQuery(
            DashboardTabs.PageUrl(Key, projectId),
            (DatabaseField, database),
            (QueueField, queue),
            (TabField, tab is { Length: > 0 } and not DefaultTab ? tab : null),
            (StateField, tab is MessagesTab && state is { Length: > 0 } ? state : null),
            (MessageField, tab is MessagesTab or DeadTab && message is { Length: > 0 } ? message : null),
            (RangeField, range is { Length: > 0 } and not DefaultRange ? range : null),
            (CursorField, tab is MessagesTab or DeadTab ? cursor : null));

    public static string FragmentUrl(string projectId, QueuesQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return WorkspaceExpressions.WithQuery(
            FragmentPath,
            (DashboardTabScopes.ProjectQuery, projectId),
            (DatabaseField, query.Database),
            (QueueField, query.Queue),
            (TabField, query.Queue.Length > 0 && query.Tab != DefaultTab ? query.Tab : null),
            (StateField, query.Queue.Length > 0 && query.Tab == MessagesTab ? query.State : null),
            (MessageField, query.Queue.Length > 0 && query.Tab is MessagesTab or DeadTab ? query.Message : null),
            (RangeField, query.Range != DefaultRange ? query.Range : null),
            (SearchField, query.Queue.Length == 0 ? query.Search : null),
            (SortField, query.Queue.Length == 0 && query.Sort != "problems" ? query.Sort : null),
            (CursorField, query.Cursor));
    }

    public static string StreamUrl(string projectId, QueuesQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return WorkspaceExpressions.WithQuery(
            StreamPath,
            (DashboardTabScopes.ProjectQuery, projectId),
            (DatabaseField, query.Database),
            (QueueField, query.Queue),
            (TabField, query.Queue.Length > 0 && query.Tab != DefaultTab ? query.Tab : null),
            (StateField, query.Queue.Length > 0 && query.Tab == MessagesTab ? query.State : null),
            (MessageField, query.Queue.Length > 0 && query.Tab is MessagesTab or DeadTab ? query.Message : null),
            (RangeField, query.Range != DefaultRange ? query.Range : null),
            (SearchField, query.Queue.Length == 0 ? query.Search : null),
            (SortField, query.Queue.Length == 0 && query.Sort != "problems" ? query.Sort : null),
            (CursorField, query.Cursor));
    }

    public static string ActionUrl(string projectId, string action) =>
        DashboardTabs.ActionUrl(Key, action, projectId);

    public static string? RedirectFromDatabases(IQueryCollection query, string projectId)
    {
        ArgumentNullException.ThrowIfNull(query);
        var db = query[DatabaseField].FirstOrDefault()?.Trim() ?? string.Empty;
        var queue = query[QueueField].FirstOrDefault()?.Trim() ?? string.Empty;
        var state = query[StateField].FirstOrDefault()?.Trim() ?? string.Empty;
        var message = query[MessageField].FirstOrDefault()?.Trim() ?? string.Empty;
        var cursor = query[CursorField].FirstOrDefault()?.Trim() ?? string.Empty;
        if (queue.Length == 0)
        {
            return null;
        }

        if (db.Length == 0)
        {
            return ProjectUrl(projectId);
        }

        var tab = state == "dead" ? DeadTab : MessagesTab;
        return QueueUrl(
            projectId,
            db,
            queue,
            tab,
            tab == MessagesTab && state.Length > 0 ? state : null,
            message.Length > 0 ? message : null,
            null,
            cursor.Length > 0 ? cursor : null);
    }
}
