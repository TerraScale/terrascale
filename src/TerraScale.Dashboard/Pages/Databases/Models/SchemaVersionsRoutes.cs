using System.Globalization;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.Models;

public static class SchemaVersionsRoutes
{
    public const string ViewField = "view";
    public const string ViewValue = "schemas";
    public const string TenantField = "tenant";
    public const string SectionField = "svs";
    public const string NameField = "svn";
    public const string VersionField = "svv";
    public const string PageField = "svp";
    public const string BaseField = "svb";
    public const string DbSearchField = "svq";
    public const string DbCursorField = "svc";
    public const string TenantSearchField = "svtq";
    public const string VersionsSection = "versions";
    public const string AuthorSection = "author";
    public const string RolloutSection = "rollout";
    public const string PanelId = "schema-versions";
    public const string PanelSelector = "#schema-versions";
    public const string DraftAction = "schemas/draft";
    public const string RolloutAction = "schemas/rollout";
    public const string PresetBase = "preset:";
    public const string DatabaseBase = "db:";
    public const string VersionBase = "version";
    public const int MaxRolloutDatabases = 25;
    public const int RolloutChunk = 5;
    public const int VersionsPageSize = 50;
    public const int DirectoryPageSize = 25;
    public const int TenantMatches = 12;

    public static IReadOnlyList<(string Key, string Label, string Icon)> Sections { get; } =
    [
        (VersionsSection, "Versions", "Layers"),
        (AuthorSection, "Author", "Sliders"),
        (RolloutSection, "Roll out", "RadioTower"),
    ];

    public static string Section(string raw) => raw is AuthorSection or RolloutSection ? raw : VersionsSection;

    public static int? Version(string raw) =>
        int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value is >= 1 and <= 1_000_000 ? value : null;

    public static string ActionUrl(string projectId, string action) => DashboardTabs.ActionUrl(DatabasesRoutes.Key, action, projectId);

    public static string FragmentRoute => DashboardTabs.FragmentUrl(DatabasesRoutes.Key, null);

    public static string FormAction => DashboardTabs.PageUrl(DatabasesRoutes.Key, null);

    public static string Busy(string projectId, string action, params ReadOnlySpan<string?> keys) =>
        DashboardBusy.Signal([DatabasesRoutes.Key, projectId, "schemas", action, .. keys]);
}

public sealed record SchemaVersionsState(
    string Section,
    string Name,
    int? Version,
    string Page,
    string Base,
    string DbSearch,
    string DbCursor,
    string TenantSearch,
    string Tenant)
{
    public static SchemaVersionsState From(WorkspaceView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return new(
            SchemaVersionsRoutes.Section(view[SchemaVersionsRoutes.SectionField]),
            Bounded(view[SchemaVersionsRoutes.NameField], 63),
            SchemaVersionsRoutes.Version(view[SchemaVersionsRoutes.VersionField]),
            Bounded(view[SchemaVersionsRoutes.PageField], 512),
            Bounded(view[SchemaVersionsRoutes.BaseField], 80),
            Bounded(view[SchemaVersionsRoutes.DbSearchField], 120),
            Bounded(view[SchemaVersionsRoutes.DbCursorField], 512),
            Bounded(view[SchemaVersionsRoutes.TenantSearchField], 120),
            Bounded(view[SchemaVersionsRoutes.TenantField], 120));
    }

    public bool HasVersion => Name.Length > 0 && Version is not null;

    public string VersionText => Version?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;

    public IReadOnlyList<(string Name, string Value)> Hidden(params ReadOnlySpan<string> omit)
    {
        var all = new List<(string Name, string Value)>
        {
            (SchemaVersionsRoutes.ViewField, SchemaVersionsRoutes.ViewValue),
            (SchemaVersionsRoutes.SectionField, Section),
            (SchemaVersionsRoutes.NameField, Name),
            (SchemaVersionsRoutes.VersionField, VersionText),
            (SchemaVersionsRoutes.PageField, Page),
            (SchemaVersionsRoutes.BaseField, Base),
            (SchemaVersionsRoutes.DbSearchField, DbSearch),
            (SchemaVersionsRoutes.DbCursorField, DbCursor),
            (SchemaVersionsRoutes.TenantSearchField, TenantSearch),
            (SchemaVersionsRoutes.TenantField, Tenant),
        };
        var skip = omit.ToArray();
        return [.. all.Where(pair => pair.Value.Length > 0 && !skip.Contains(pair.Name, StringComparer.Ordinal))];
    }

    public string Url(string projectId) =>
        WorkspaceExpressions.WithQuery(
            DatabasesRoutes.ListUrl(projectId),
            (SchemaVersionsRoutes.ViewField, SchemaVersionsRoutes.ViewValue),
            (SchemaVersionsRoutes.SectionField, Section == SchemaVersionsRoutes.VersionsSection ? null : Section),
            (SchemaVersionsRoutes.NameField, Name),
            (SchemaVersionsRoutes.VersionField, VersionText),
            (SchemaVersionsRoutes.PageField, Section == SchemaVersionsRoutes.VersionsSection ? Page : null),
            (SchemaVersionsRoutes.BaseField, Section == SchemaVersionsRoutes.AuthorSection ? Base : null),
            (SchemaVersionsRoutes.DbSearchField, Section == SchemaVersionsRoutes.RolloutSection ? DbSearch : null),
            (SchemaVersionsRoutes.DbCursorField, Section == SchemaVersionsRoutes.RolloutSection ? DbCursor : null),
            (SchemaVersionsRoutes.TenantSearchField, Section == SchemaVersionsRoutes.RolloutSection ? TenantSearch : null),
            (SchemaVersionsRoutes.TenantField, Tenant));

    public SchemaVersionsState ToSection(string section) => this with { Section = section, DbCursor = string.Empty };

    public SchemaVersionsState ToVersion(string name, int version) => this with { Name = name, Version = version };

    private static string Bounded(string value, int max) => value.Length <= max ? value : string.Empty;
}
