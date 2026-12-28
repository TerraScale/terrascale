using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Explorer.Models;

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
    string FilterValue,
    bool Feed = false)
{
    public const string DefaultSort = "-createdAt";
    public const int DefaultLimit = 25;
    public const int MaxLimit = 200;
    public const int MaxOffset = int.MaxValue - MaxLimit;
    public const int MaxSearchLength = 512;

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

    public IReadOnlyList<(string Value, string Label)> SortOptionsFor(CollectionDefinition? definition)
    {
        var options = new List<(string Value, string Label)>(SystemSortOptions);
        foreach (var field in definition?.Fields ?? [])
        {
            if (field.Type is FieldType.Json)
            {
                continue;
            }

            options.Add((field.Name, $"{field.Name} ascending"));
            options.Add(($"-{field.Name}", $"{field.Name} descending"));
        }

        if (!options.Any(option => string.Equals(option.Value, Sort, StringComparison.Ordinal)))
        {
            options.Add((Sort, Sort.StartsWith('-') ? $"{Sort[1..]} descending" : $"{Sort} ascending"));
        }

        return options;
    }

    public string IncludeText => string.Join(", ", Include);

    public bool IsSearch => Search.Length > 0;

    public bool IsNullOp => FilterOp is "isNull" or "isNotNull";

    public const string AgainstQuery = "against";

    public const string AgainstField = "field";

    public static bool CanCompareFields(string op) => op is "eq" or "neq" or "gt" or "gte" or "lt" or "lte";

    public bool CompareField { get; init; }

    public bool IsFieldComparison => CompareField && FilterField.Length > 0 && CanCompareFields(FilterOp);

    public bool IsFirstPage => Offset == 0;

    public const int MaxIncludes = 8;

    public string? InputError { get; init; }

    public string Tenant { get; init; } = string.Empty;

    public bool Cards { get; init; }

    public string? TenantFilter => Tenant.Length > 0 ? Tenant : null;

    public bool CanQuery => InputError is null;

    public static ExplorerState From(WorkspaceView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        var requestedIncludes = SchemaForms.List(view["include"]).Distinct(StringComparer.Ordinal).ToArray();
        var sort = view["sort"].Length > 0 ? view["sort"] : DefaultSort;
        var sortField = sort.StartsWith('-') ? sort[1..] : sort;
        var field = view["field"];
        var problems = new List<string>();
        if (!FieldPaths.IsValid(sortField))
        {
            problems.Add($"Sort field '{sortField}' is not a valid field path.");
        }

        if (field.Length > 0 && !FieldPaths.IsValid(field))
        {
            problems.Add($"Filter field '{field}' is not a valid field path.");
        }

        if (requestedIncludes.Where(name => !SchemaForms.IsName(name)).ToArray() is { Length: > 0 } invalidIncludes)
        {
            problems.Add($"Relation {string.Join(", ", invalidIncludes.Select(static name => $"'{name}'"))} is not a valid relation name.");
        }

        if (requestedIncludes.Length > MaxIncludes)
        {
            problems.Add($"Include at most {MaxIncludes} relations.");
        }

        if (problems.Count > 0)
        {
            problems.Add(FieldPaths.Rule);
        }

        var compareField = string.Equals(view[AgainstQuery], AgainstField, StringComparison.Ordinal);
        if (compareField && field.Length > 0 && CanCompareFields(FilterOps.Any(o => string.Equals(o.Value, view["op"], StringComparison.Ordinal)) ? view["op"] : "eq") && view["value"].Length > 0 && !FieldPaths.IsValid(view["value"]))
        {
            problems.Add($"Compared field '{view["value"]}' is not a valid field path.");
        }

        var search = view["q"];
        if (search.Length > MaxSearchLength)
        {
            problems.Add($"Search query may be at most {MaxSearchLength} characters.");
        }

        return new ExplorerState(
            view["db"],
            view["col"],
            search,
            requestedIncludes,
            sort,
            view.Number("limit", DefaultLimit, 1, MaxLimit),
            view.Number("offset", 0, 0, MaxOffset),
            field,
            FilterOps.Any(o => string.Equals(o.Value, view["op"], StringComparison.Ordinal)) ? view["op"] : "eq",
            view["value"],
            view[ExplorerRoutes.FeedQuery] == "1")
        {
            InputError = problems.Count > 0 ? string.Join(" ", problems) : null,
            CompareField = compareField,
            Tenant = view[DatabaseTargets.DatabaseQuery].Length > 0 ? view[DatabaseTargets.TenantQuery] : string.Empty,
            Cards = string.Equals(view[ExplorerRoutes.ViewQuery], ExplorerRoutes.CardsView, StringComparison.Ordinal),
        };
    }

    public DashboardError? InputProblem => InputError is { } message
        ? new DashboardError("Check the query", message, StatusCodes.Status400BadRequest, DashboardTones.Warn, ApiErrorCodes.ValidationError)
        : null;

    public ExplorerState For(string database, string collection) => this with { Database = database, Collection = collection };

    public string PageUrl(string projectId) => Url(DashboardTabs.PageUrl(ExplorerRoutes.Key, projectId));

    public string FragmentUrl(string projectId) => Url(DashboardTabs.FragmentUrl(ExplorerRoutes.Key, projectId));

    public string StreamUrl(string projectId) => Url(DashboardTabs.StreamUrl(ExplorerRoutes.Key, projectId));

    public string LiveQueryUrl(string projectId, string? snapshot) =>
        WorkspaceExpressions.WithQuery(
            (this with { Offset = 0 }).Url(WorkspaceExpressions.WithQuery(ExplorerRoutes.LiveQueryRoute, (DashboardTabScopes.ProjectQuery, projectId))),
            (ExplorerRoutes.ViewQuery, Cards ? null : ExplorerRoutes.GridView),
            (ExplorerRoutes.SnapshotQuery, snapshot));

    public string FragmentAt(string projectId, int offset) => (this with { Offset = Math.Max(0, offset) }).FragmentUrl(projectId);

    public static ExplorerState Initial(string database, string collection) =>
        new(database, collection, string.Empty, [], DefaultSort, DefaultLimit, 0, string.Empty, "eq", string.Empty);

    public ExplorerState WithoutSearch() => this with { Search = string.Empty, Offset = 0 };

    public ExplorerState Reset() => Initial(Database, Collection) with { Tenant = Tenant, Cards = Cards };

    public ExplorerState Select(string collection) => Initial(Database, collection) with { Tenant = Tenant, Cards = Cards };

    private string Url(string baseUrl) =>
        WorkspaceExpressions.WithQuery(
            baseUrl,
            ("db", Database),
            (DatabaseTargets.TenantQuery, TenantFilter),
            ("col", Collection),
            ("q", Search),
            ("include", Include.Count > 0 ? string.Join(',', Include) : null),
            ("sort", string.Equals(Sort, DefaultSort, StringComparison.Ordinal) ? null : Sort),
            ("limit", Limit == DefaultLimit ? null : Limit.ToString(CultureInfo.InvariantCulture)),
            ("offset", Offset == 0 ? null : Offset.ToString(CultureInfo.InvariantCulture)),
            ("field", FilterField),
            ("op", FilterField.Length > 0 ? FilterOp : null),
            ("value", FilterField.Length > 0 ? FilterValue : null),
            (AgainstQuery, IsFieldComparison ? AgainstField : null),
            (ExplorerRoutes.FeedQuery, Feed ? "1" : null),
            (ExplorerRoutes.ViewQuery, Cards ? ExplorerRoutes.CardsView : null));

    public string TargetKey(string projectId) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{projectId}\u001f{Tenant}\u001f{Database}\u001f{Collection}")))[..16];

    public string FeedId(string projectId) => $"{ExplorerRoutes.FeedIdPrefix}-{TargetKey(projectId)}";

    public string ImportFormId(string projectId) => $"explorer-import-{TargetKey(projectId)}";

    public string InsertFormId(string projectId) => $"explorer-insert-{TargetKey(projectId)}";

    public string InsertBodyId(string projectId) => $"explorer-insert-json-{TargetKey(projectId)}";

    public string EditorId(string projectId, string documentId) => $"doceditor-{Collection}-{documentId}-{TargetKey(projectId)}";

    public string UpdateBusy(string projectId, string documentId) => ExplorerRoutes.Busy(projectId, "update", Database, Collection, documentId);

    public string FeedToggleUrl(string projectId) => (this with { Feed = !Feed }).PageUrl(projectId);

    public string FeedToggleFragment(string projectId) => (this with { Feed = !Feed }).FragmentUrl(projectId);

    public string EditorUrl(string projectId, string documentId) =>
        WorkspaceExpressions.WithQuery(
            ExplorerRoutes.EditorRoute,
            (DashboardTabScopes.ProjectQuery, projectId),
            ("db", Database),
            (DatabaseTargets.TenantQuery, TenantFilter),
            ("col", Collection),
            ("include", Include.Count > 0 ? string.Join(',', Include) : null),
            (ExplorerRoutes.DocumentQuery, documentId));

    public string LiveUrl(string projectId) =>
        WorkspaceExpressions.WithQuery(
            ExplorerRoutes.LiveRoute,
            (DashboardTabScopes.ProjectQuery, projectId),
            ("db", Database),
            (DatabaseTargets.TenantQuery, TenantFilter),
            ("col", Collection));

    public string PageAt(string projectId, int offset) => (this with { Offset = Math.Max(0, offset) }).PageUrl(projectId);
}
