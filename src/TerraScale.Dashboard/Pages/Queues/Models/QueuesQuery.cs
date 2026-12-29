using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Queues.Models;

public sealed record QueuesQuery(
    string Database,
    string Queue,
    string Tab,
    string State,
    string Message,
    string Range,
    string Search,
    string Sort,
    string Cursor)
{
    public bool IsDetail => Database.Length > 0 && Queue.Length > 0;

    public static QueuesQuery From(WorkspaceView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        var database = view[QueuesRoutes.DatabaseField].Trim();
        var queue = database.Length > 0 ? view[QueuesRoutes.QueueField].Trim() : string.Empty;
        var tab = queue.Length > 0 ? QueuesRoutes.TabOf(view[QueuesRoutes.TabField].Trim()) : QueuesRoutes.DefaultTab;
        var state = tab == QueuesRoutes.DeadTab ? QueueText.DeadState : QueueText.NormalizeState(view[QueuesRoutes.StateField]);
        var message = queue.Length > 0 && tab is QueuesRoutes.MessagesTab or QueuesRoutes.DeadTab ? view[QueuesRoutes.MessageField].Trim() : string.Empty;
        var range = QueuesRoutes.RangeOf(view[QueuesRoutes.RangeField].Trim());
        var search = queue.Length == 0 ? view[QueuesRoutes.SearchField].Trim() : string.Empty;
        var sort = QueuesRoutes.SortOf(view[QueuesRoutes.SortField].Trim());
        var cursor = view[QueuesRoutes.CursorField].Trim();
        return new QueuesQuery(database, queue, tab, state, message, range, search, sort, cursor);
    }

    public string PageUrl(string projectId) =>
        IsDetail
            ? QueuesRoutes.QueueUrl(projectId, Database, Queue, Tab, State, Message, Range, Cursor)
            : QueuesRoutes.ProjectUrl(projectId, Database, Range, Search, Sort, Cursor);

    public string PushScript(string projectId) =>
        $"if (location.pathname === '/app/queues') {{ history.pushState(history.state, '', {DashboardJson.JsString(PageUrl(projectId))}); }}";

    public string ReplaceScript(string projectId) =>
        $"if (location.pathname === '/app/queues') {{ history.replaceState(history.state, '', {DashboardJson.JsString(PageUrl(projectId))}); }}";
}
