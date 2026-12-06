using System.Globalization;
using TerraScale.Dashboard.Pages.Databases;
using TerraScale.Dashboard.Pages.Projects;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Explorer;

public sealed record ExplorerState(
    string Database,
    string Collection,
    string Search,
    IReadOnlyList<string> Include,
    string Sort,
    int Limit,
    int Offset,
    string FilterField,
    string FilterOp,
    string FilterValue)
{
    public const string DefaultSort = "-createdAt";
    public const int DefaultLimit = 25;
    public const int MaxLimit = 200;

    public static IReadOnlyList<(string Value, string Label)> SystemSortOptions { get; } =
    [
        ("-createdAt", "Newest first (createdAt desc)"),
        ("createdAt", "Oldest first (createdAt asc)"),
        ("-updatedAt", "Recently updated (updatedAt desc)"),
        ("updatedAt", "Least recently updated (updatedAt asc)"),
    ];

    public const string InSeparatorHint = "Separate values with commas.";

    public static IReadOnlyList<(string Value, string Label)> FilterOps { get; } =
    [
        ("eq", "="),
        ("neq", "≠"),
        ("gt", ">"),
        ("gte", "≥"),
        ("lt", "<"),
        ("lte", "≤"),
        ("in", "in list"),
        ("notIn", "not in list"),
        ("contains", "contains"),
        ("iContains", "contains (any case)"),
        ("startsWith", "starts with"),
        ("isNull", "is null"),
        ("isNotNull", "is not null"),
    ];

    public static IReadOnlyList<(string Value, string Label)> SortOptionsFor(CollectionDefinition? definition)
    {
        if (definition is null)
        {
            return SystemSortOptions;
        }

        var options = new List<(string Value, string Label)>(SystemSortOptions);
        foreach (var field in definition.Fields)
        {
            if (field.Type is FieldType.Json)
            {
                continue;
            }

            options.Add((field.Name, $"{field.Name} ascending"));
            options.Add(($"-{field.Name}", $"{field.Name} descending"));
        }

        return options;
    }

    public string IncludeText => string.Join(", ", Include);

    public bool IsSearch => Search.Length > 0;

    public bool IsNullOp => FilterOp is "isNull" or "isNotNull";

    public bool IsFirstPage => Offset == 0;

    public static ExplorerState From(WorkspaceView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        var include = SchemaForms.List(view["include"]).Where(SchemaForms.IsName).Distinct(StringComparer.Ordinal).Take(8).ToArray();
        var sort = view["sort"];
        var sortField = sort.TrimStart('-');
        return new ExplorerState(
            view[DatabasesView.DatabaseField],
            view["col"],
            view["q"].Length > 200 ? view["q"][..200] : view["q"],
            include,
            SchemaForms.IsFieldName(sortField) ? sort : DefaultSort,
            view.Number("limit", DefaultLimit, 1, MaxLimit),
            view.Number("offset", 0, 0, 1_000_000),
            SchemaForms.IsFieldName(view["field"]) ? view["field"] : string.Empty,
            FilterOps.Any(o => string.Equals(o.Value, view["op"], StringComparison.Ordinal)) ? view["op"] : "eq",
            view["value"]);
    }

    public ExplorerState For(string database, string collection) => this with { Database = database, Collection = collection };

    public string PageUrl(string projectId) => Url(DashboardTabs.PageUrl(ExplorerView.Key, projectId));

    public string FragmentUrl(string projectId) => Url(DashboardTabs.FragmentUrl(ExplorerView.Key, projectId));

    public string StreamUrl(string projectId) => Url(DashboardTabs.StreamUrl(ExplorerView.Key, projectId));

    public string LiveQueryUrl(string projectId) =>
        (this with { Offset = 0 }).Url(WorkspaceExpressions.WithQuery(ExplorerView.LiveQueryRoute, (DashboardTabScopes.ProjectQuery, projectId)));

    public string FragmentAt(string projectId, int offset) => (this with { Offset = Math.Max(0, offset) }).FragmentUrl(projectId);

    public static ExplorerState Initial(string database, string collection) =>
        new(database, collection, string.Empty, [], DefaultSort, DefaultLimit, 0, string.Empty, "eq", string.Empty);

    private string Url(string baseUrl) =>
        WorkspaceExpressions.WithQuery(
            baseUrl,
            ("db", Database),
            ("col", Collection),
            ("q", Search),
            ("include", Include.Count > 0 ? string.Join(',', Include) : null),
            ("sort", string.Equals(Sort, DefaultSort, StringComparison.Ordinal) ? null : Sort),
            ("limit", Limit == DefaultLimit ? null : Limit.ToString(CultureInfo.InvariantCulture)),
            ("offset", Offset == 0 ? null : Offset.ToString(CultureInfo.InvariantCulture)),
            ("field", FilterField),
            ("op", FilterField.Length > 0 ? FilterOp : null),
            ("value", FilterField.Length > 0 ? FilterValue : null));

    public string LiveUrl(string projectId) =>
        WorkspaceExpressions.WithQuery(
            ExplorerView.LiveRoute,
            (DashboardTabScopes.ProjectQuery, projectId),
            ("db", Database),
            ("col", Collection));

    public string ExportUrl(string projectId, string format) =>
        WorkspaceExpressions.WithQuery(
            ExplorerView.ExportRoute,
            (DashboardTabScopes.ProjectQuery, projectId),
            ("db", Database),
            ("col", Collection),
            ("sort", Sort),
            ("field", FilterField),
            ("op", FilterField.Length > 0 ? FilterOp : null),
            ("value", FilterField.Length > 0 ? FilterValue : null),
            (ExplorerExportEndpoint.FormatQuery, format));

    public string PageAt(string projectId, int offset) => (this with { Offset = Math.Max(0, offset) }).PageUrl(projectId);
}
