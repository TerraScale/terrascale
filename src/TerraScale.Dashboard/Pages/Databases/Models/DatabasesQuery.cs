using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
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

public static class DirectoryScopes
{
    public const string Databases = "databases";
}

public static class SetupStates
{
    public const string Ready = "ready";
    public const string Pending = "pending";
    public const string Blocked = "blocked";
    public const string Failed = "failed";

    public static IReadOnlyList<string> All { get; } = [Ready, Pending, Blocked, Failed];

    public static string Parse(string raw) => raw is Ready or Pending or Blocked or Failed ? raw : string.Empty;

    public static string Label(string state) => state switch
    {
        Ready => "Ready",
        Pending => "Awaiting first write",
        Blocked => "Review schema",
        Failed => "Setup failed",
        _ => "Any state",
    };
}

public sealed record DirectoryFilters(string Environment, string Service, string Template, int? Version, string State)
{
    public const int MaxLength = 64;

    public static DirectoryFilters None { get; } = new(string.Empty, string.Empty, string.Empty, null, string.Empty);

    public int Count =>
        (Environment.Length > 0 ? 1 : 0) + (Service.Length > 0 ? 1 : 0) + (Template.Length > 0 ? 1 : 0) + (Version is null ? 0 : 1) + (State.Length > 0 ? 1 : 0);

    public bool Any => Count > 0;

    public string? VersionText => Version?.ToString(CultureInfo.InvariantCulture);

    public static DirectoryFilters From(Func<string, string> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        var template = Slug(read(DatabasesRoutes.TemplateField));
        var version = template.Length > 0 && int.TryParse(read(DatabasesRoutes.VersionField), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : (int?)null;
        return new DirectoryFilters(
            Slug(read(DatabasesRoutes.EnvironmentField)),
            Slug(read(DatabasesRoutes.ServiceField)),
            template,
            version,
            SetupStates.Parse(read(DatabasesRoutes.StateField)));
    }

    private static string Slug(string raw)
    {
        var trimmed = raw.Trim();
        return trimmed.Length is > 0 and <= MaxLength && trimmed.All(static c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.')
            ? trimmed
            : string.Empty;
    }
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
    public const int MaxBackLength = 1024;

    public bool ExplicitView { get; init; }

    public string Type { get; init; } = string.Empty;

    public bool AcrossTenants { get; init; }

    public DirectoryFilters Filters { get; init; } = DirectoryFilters.None;

    public bool Overview { get; init; }

    public string Back { get; init; } = string.Empty;

    public bool IsBare => !ExplicitView && Tenant.Length == 0 && Database.Length == 0 && Search.Length == 0 && Cursor.Length == 0
        && Type.Length == 0 && !AcrossTenants && !Filters.Any;

    public bool IsFirstPage => Cursor.Length == 0;

    public bool Narrowed => Search.Length > 0 || Type.Length > 0 || Filters.Any;

    public static DatabasesQuery From(WorkspaceView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return Read(key => view[key]);
    }

    public static DatabasesQuery Read(Func<string, string> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        var rawView = read(DatabasesRoutes.ViewField);
        var tenant = read(DatabasesRoutes.TenantField);
        var parsed = DatabasesViews.Parse(rawView);
        var search = read(DatabasesRoutes.SearchField);
        var view = tenant.Length > 0 && parsed == DatabasesViews.Standard ? DatabasesViews.Tenants : parsed;
        var type = read(DatabasesRoutes.TypeField);
        var back = read(DatabasesRoutes.BackField);
        var database = read(DatabasesRoutes.DatabaseField);
        return new DatabasesQuery(
            view,
            tenant,
            database,
            search.Length > MaxSearchLength ? search[..MaxSearchLength] : search,
            database.Length > 0 ? string.Empty : read(DatabasesRoutes.CursorField),
            read(DatabasesRoutes.CollectionField),
            DatabasesRoutes.RangeOf(read(DatabasesRoutes.RangeField)))
        {
            ExplicitView = rawView.Length > 0,
            Type = view == DatabasesViews.Tenants && tenant.Length == 0 && type.Length <= DirectoryFilters.MaxLength ? type : string.Empty,
            AcrossTenants = view == DatabasesViews.Tenants && tenant.Length == 0 && read(DatabasesRoutes.ScopeField) == DirectoryScopes.Databases,
            Filters = view == DatabasesViews.Tenants && tenant.Length == 0 ? DirectoryFilters.From(read) : DirectoryFilters.None,
            Overview = tenant.Length > 0 && read(DatabasesRoutes.OverviewField) == "1",
            Back = back.Length <= MaxBackLength ? back : string.Empty,
        };
    }

    public DatabasesQuery? Return => Back.Length == 0 ? null : Decode(Back);

    public DatabasesQuery WithDatabase(string database) => this with { Database = database ?? string.Empty };

    public DatabasesQuery Directory() => this with { Database = string.Empty, Collection = string.Empty };

    public DatabasesQuery Page(string? cursor) => this with { Database = string.Empty, Collection = string.Empty, Cursor = cursor ?? string.Empty };

    public (string Name, string? Value)[] Fields(bool withBack = true) =>
    [
        (DatabasesRoutes.ViewField, View),
        (DatabasesRoutes.TenantField, View == DatabasesViews.Standard ? null : Tenant),
        (DatabasesRoutes.OverviewField, Overview && Tenant.Length > 0 ? "1" : null),
        (DatabasesRoutes.ScopeField, AcrossTenants ? DirectoryScopes.Databases : null),
        (DatabasesRoutes.TypeField, AcrossTenants ? null : Type),
        (DatabasesRoutes.EnvironmentField, AcrossTenants ? Filters.Environment : null),
        (DatabasesRoutes.ServiceField, AcrossTenants ? Filters.Service : null),
        (DatabasesRoutes.TemplateField, AcrossTenants ? Filters.Template : null),
        (DatabasesRoutes.VersionField, AcrossTenants ? Filters.VersionText : null),
        (DatabasesRoutes.StateField, AcrossTenants ? Filters.State : null),
        (DatabasesRoutes.SearchField, Search),
        (DatabasesRoutes.CursorField, Cursor),
        (DatabasesRoutes.RangeField, Range == DatabasesRoutes.DefaultRange ? null : Range),
        (DatabasesRoutes.BackField, withBack ? Back : null),
    ];

    public string Encode()
    {
        var full = Join(Fields());
        return full.Length <= MaxBackLength ? full : Join(Fields(withBack: false));
    }

    public static DatabasesQuery? Decode(string encoded)
    {
        if (encoded is not { Length: > 0 and <= MaxBackLength })
        {
            return null;
        }

        var pairs = QueryHelpers.ParseQuery(encoded.StartsWith('?') ? encoded : $"?{encoded}");
        var decoded = Read(key => pairs.TryGetValue(key, out var values) && values.Count > 0 ? (values[0] ?? string.Empty).Trim() : string.Empty);
        return decoded with { Database = string.Empty, Collection = string.Empty, Range = DatabasesRoutes.DefaultRange };
    }

    public string ReplaceScript()
    {
        var pairs = string.Join(", ", new (string Key, string Value)[]
        {
            (DatabasesRoutes.ViewField, ExplicitView || View != DatabasesViews.Standard ? View : string.Empty),
            (DatabasesRoutes.TenantField, Tenant),
            (DatabasesRoutes.DatabaseField, Database),
            (DatabasesRoutes.CollectionField, Database.Length == 0 ? string.Empty : Collection),
            (DatabasesRoutes.SearchField, Search),
            (DatabasesRoutes.CursorField, Cursor),
            (DatabasesRoutes.RangeField, Range == DatabasesRoutes.DefaultRange ? string.Empty : Range),
        }.Select(static pair => $"[{DashboardJson.JsString(pair.Key)}, {DashboardJson.JsString(pair.Value)}]"));
        return $"if (location.pathname === {DashboardJson.JsString($"/app/{DatabasesRoutes.Key}")}) {{ const u = new URL(location.href); const p = u.searchParams; "
            + $"[{pairs}].forEach(([k, v]) => v ? p.set(k, v) : p.delete(k)); "
            + "const q = p.toString(); history.replaceState(history.state, '', u.pathname + (q ? '?' + q : '') + u.hash); }";
    }

    private static string Join((string Name, string? Value)[] fields)
    {
        var builder = new StringBuilder();
        foreach (var (name, value) in fields)
        {
            if (value is not { Length: > 0 })
            {
                continue;
            }

            builder.Append(builder.Length == 0 ? string.Empty : "&").Append(Uri.EscapeDataString(name)).Append('=').Append(Uri.EscapeDataString(value));
        }

        return builder.ToString();
    }
}
