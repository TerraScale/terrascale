using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Explorer.Models;

public static class ExplorerRoutes
{
    public const string Key = "explorer";
    public const string LiveRoute = "/app/_/explorer/live";
    public const string LiveQueryRoute = "/app/_/explorer/live-query";
    public const string ExportRoute = "/app/_/explorer/export";
    public const string EditorRoute = "/app/_/explorer/editor";
    public const string FormatQuery = "format";
    public const string ExportLimitQuery = "exportLimit";
    public const string DocumentQuery = "id";
    public const string FeedQuery = "feed";
    public const string ViewQuery = "view";
    public const string CardsView = "cards";
    public const string GridView = "grid";
    public const string SnapshotQuery = "snap";
    public const string ExportSearchNote = "Export streams the filter and sort above; it cannot apply full-text search. Clear the search to export, or narrow the filter instead.";
    public const string DocumentsId = "explorer-documents";
    public const string GridBodyId = "explorer-grid-body";
    public const int MaxGridColumns = 8;
    public const string LiveTotalSignal = "_explorerLiveTotal";
    public const string LiveStatusSignal = "_explorerLiveStatus";
    public const string LiveActiveSignal = "_explorerLiveActive";
    public const string FeedStatusSignal = "_explorerFeedStatus";
    public const string FeedIndicatorSignal = "_explorerFeedLive";
    public const string FeedIdPrefix = "explorer-live-feed";
    public const int MaxFeedItems = 40;
    public const string LiveQueryName = "explorer";
    public const string FilterOpSignal = "_filterOp";
    public const string FilterAgainstSignal = "_filterAgainst";
    public const string PatchMode = "patch";
    public const string ReplaceMode = "replace";

    private static readonly string[] SystemFields = ["id", "createdAt", "updatedAt"];

    public static IReadOnlyList<string> System => SystemFields;

    public static string RowId(string documentId) => $"doc-{documentId}";

    public static string GridRowId(string documentId) => $"grid-row-{documentId}";

    public static string GridSnapshotHash(IReadOnlyList<string> columns, IReadOnlyList<StoredDocument> items, long? total)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(items);
        var builder = new StringBuilder(columns.Count * 12 + items.Count * 36 + 16);
        builder.Append(total?.ToString(CultureInfo.InvariantCulture) ?? "none").Append('\u001e');
        foreach (var column in columns)
        {
            builder.Append(column).Append('\u001f');
        }

        builder.Append('\u001e');
        foreach (var item in items)
        {
            builder.Append(item.Id).Append(':').Append(item.UpdatedAt.UtcTicks.ToString(CultureInfo.InvariantCulture)).Append('\u001f');
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())))[..16];
    }

    public static IReadOnlyList<string> GridColumns(CollectionDefinition? definition, IReadOnlyList<StoredDocument> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        return (definition?.Fields ?? []).Select(static field => field.Name)
            .Concat(items.SelectMany(static doc => doc.Data.Keys))
            .Distinct(StringComparer.Ordinal)
            .Take(MaxGridColumns)
            .ToArray();
    }

    public static int GridColumnCount(CollectionDefinition? definition, IReadOnlyList<StoredDocument> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        return (definition?.Fields ?? []).Select(static field => field.Name)
            .Concat(items.SelectMany(static doc => doc.Data.Keys))
            .Distinct(StringComparer.Ordinal)
            .Count();
    }

    public static string RowViewId(string documentId) => $"docview-{documentId}";

    public const string LiveField = "live";

    public const string HeldNote = "No longer in this view: it was changed or deleted elsewhere. Your unsaved edits are kept here; save them or close the editor.";

    public const string TargetProblem = "Open the editor from a document row: the database, collection or document id in this request is not valid.";

    public static bool IsDocumentId(string value) =>
        value.Length is > 0 and <= 128
        && value.All(static c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_' or '-');

    public static bool IsTarget(ExplorerState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return SchemaForms.IsName(state.Database) && (state.Collection.Length == 0 || SchemaForms.IsName(state.Collection));
    }

    public static string DeleteMessage(ExplorerState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return $"This permanently removes the document from {state.Collection} in {state.Database}. Apps that read it will no longer find it. This cannot be undone.";
    }

    public static string Busy(string projectId, string action, params ReadOnlySpan<string?> keys) =>
        DashboardBusy.Signal([Key, projectId, action, .. keys]);

    public static bool Touches(DashboardLiveEvent live, ExplorerState state)
    {
        ArgumentNullException.ThrowIfNull(live);
        ArgumentNullException.ThrowIfNull(state);
        return live.Kind is DashboardLiveKinds.DocumentInsert or DashboardLiveKinds.DocumentUpdate or DashboardLiveKinds.DocumentDelete
            && (state.Database.Length == 0 || string.Equals(live.Database, state.Database, StringComparison.Ordinal))
            && (state.Collection.Length == 0 || string.Equals(live.Collection, state.Collection, StringComparison.Ordinal));
    }

    public static bool AcceptsStreamEvent(DashboardLiveEvent live, ExplorerState state)
    {
        ArgumentNullException.ThrowIfNull(live);
        ArgumentNullException.ThrowIfNull(state);
        if (live.Kind is DashboardLiveKinds.DatabaseDeleted or DashboardLiveKinds.ProjectDeleted
            || (live.Kind is DashboardLiveKinds.SystemChange && live.Collection is "databases"))
        {
            return true;
        }

        return !state.IsFirstPage && Touches(live, state);
    }

    public static bool FollowsDocuments(ExplorerState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return !state.IsFirstPage;
    }

    public static ExplorerExportRequest ExportRequestOf(string format, string limit) =>
        new(
            ExportFormatOf(format),
            int.TryParse(limit, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? Math.Clamp(parsed, 1, CollectionExportOptions.MaxLimit)
                : CollectionExportOptions.DefaultLimit);

    private static CollectionExportFormat ExportFormatOf(string raw) =>
        string.Equals(raw, "json", StringComparison.OrdinalIgnoreCase) ? CollectionExportFormat.Json : CollectionExportFormat.Ndjson;
}
