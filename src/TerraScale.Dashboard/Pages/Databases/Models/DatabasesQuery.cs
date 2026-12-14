using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.Models;

public static class DatabasesViews
{
    public const string Standard = "standard";
    public const string Tenants = "tenants";
    public const string Schemas = "schemas";

    public static string Parse(string raw) => raw switch
    {
        Tenants => Tenants,
        Schemas => Schemas,
        _ => Standard,
    };
}

public sealed record DatabasesQuery(
    string View,
    string Tenant,
    string Database,
    string Search,
    string Cursor,
    string Collection,
    string Range)
{
    public const int MaxSearchLength = 128;

    public bool ExplicitView { get; init; }

    public bool IsBare => !ExplicitView && Tenant.Length == 0 && Database.Length == 0 && Search.Length == 0 && Cursor.Length == 0;

    public bool IsFirstPage => Cursor.Length == 0;

    public static DatabasesQuery From(WorkspaceView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        var rawView = view[DatabasesRoutes.ViewField];
        var tenant = view[DatabasesRoutes.TenantField];
        var parsed = DatabasesViews.Parse(rawView);
        var search = view[DatabasesRoutes.SearchField];
        return new DatabasesQuery(
            tenant.Length > 0 && parsed == DatabasesViews.Standard ? DatabasesViews.Tenants : parsed,
            tenant,
            view[DatabasesRoutes.DatabaseField],
            search.Length > MaxSearchLength ? search[..MaxSearchLength] : search,
            view[DatabasesRoutes.CursorField],
            view[DatabasesRoutes.CollectionField],
            DatabasesRoutes.RangeOf(view[DatabasesRoutes.RangeField]))
        {
            ExplicitView = rawView.Length > 0,
        };
    }

    public DatabasesQuery WithDatabase(string database) => this with { Database = database ?? string.Empty };

    public DatabasesQuery Directory() => this with { Database = string.Empty, Collection = string.Empty };

    public string ReplaceScript()
    {
        var pairs = string.Join(", ", new (string Key, string Value)[]
        {
            (DatabasesRoutes.ViewField, ExplicitView || View != DatabasesViews.Standard ? View : string.Empty),
            (DatabasesRoutes.TenantField, Tenant),
            (DatabasesRoutes.DatabaseField, Database),
            (DatabasesRoutes.SearchField, Search),
            (DatabasesRoutes.CursorField, Cursor),
        }.Select(static pair => $"[{DashboardJson.JsString(pair.Key)}, {DashboardJson.JsString(pair.Value)}]"));
        var dropCollection = Database.Length == 0 ? $"p.delete({DashboardJson.JsString(DatabasesRoutes.CollectionField)}); " : string.Empty;
        return $"if (location.pathname === {DashboardJson.JsString($"/app/{DatabasesRoutes.Key}")}) {{ const u = new URL(location.href); const p = u.searchParams; "
            + $"[{pairs}].forEach(([k, v]) => v ? p.set(k, v) : p.delete(k)); {dropCollection}"
            + "const q = p.toString(); history.replaceState(history.state, '', u.pathname + (q ? '?' + q : '') + u.hash); }";
    }
}
