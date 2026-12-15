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
    public const string AcrossField = "svx";
    public const string JobField = "svj";
    public const string JobCursorField = "svjc";
    public const string SelectorEnvironmentField = "sje";
    public const string SelectorServiceField = "sjs";
    public const string SelectorNameField = "sjn";
    public const string SelectorFromField = "sjf";
    public const string AcrossValue = "1";
    public const string VersionsSection = "versions";
    public const string AuthorSection = "author";
    public const string RolloutSection = "rollout";
    public const string JobsSection = "jobs";
    public const string PanelId = "schema-versions";
    public const string PanelSelector = "#schema-versions";
    public const string DraftAction = "schemas/draft";
    public const string RolloutAction = "schemas/rollout";
    public const string JobsAction = "schemas/jobs";
    public const string PresetBase = "preset:";
    public const string DatabaseBase = "db:";
    public const string VersionBase = "version";
    public const int MaxRolloutDatabases = 25;
    public const int RolloutChunk = 5;
    public const int VersionsPageSize = 50;
    public const int DirectoryPageSize = 25;
    public const int TenantMatches = 12;
    public const int JobsPageSize = 20;
    public const int SelectorSample = 10;

    public static IReadOnlyList<(string Key, string Label, string Icon)> Sections { get; } =
    [
        (VersionsSection, "Versions", "Layers"),
        (AuthorSection, "Author", "Sliders"),
        (RolloutSection, "Pilot", "RadioTower"),
        (JobsSection, "Jobs", "Activity"),
    ];

    public static string Section(string raw) => raw is AuthorSection or RolloutSection or JobsSection ? raw : VersionsSection;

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
    string Tenant,
    bool Across = false,
    string Job = "",
    string JobCursor = "",
    string SelectorEnvironment = "",
    string SelectorService = "",
    string SelectorName = "",
    int? SelectorFrom = null)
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
            Bounded(view[SchemaVersionsRoutes.TenantField], 120),
            view[SchemaVersionsRoutes.AcrossField] == SchemaVersionsRoutes.AcrossValue,
            Bounded(view[SchemaVersionsRoutes.JobField], 120),
            Bounded(view[SchemaVersionsRoutes.JobCursorField], 512),
            Bounded(view[SchemaVersionsRoutes.SelectorEnvironmentField], 63),
            Bounded(view[SchemaVersionsRoutes.SelectorServiceField], 63),
            Bounded(view[SchemaVersionsRoutes.SelectorNameField], 63),
            SchemaVersionsRoutes.Version(view[SchemaVersionsRoutes.SelectorFromField]));
    }

    public bool AcrossTenants => Across && Tenant.Length == 0;

    public string SelectorFromText => SelectorFrom?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;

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
            (SchemaVersionsRoutes.AcrossField, Across ? SchemaVersionsRoutes.AcrossValue : string.Empty),
            (SchemaVersionsRoutes.JobField, Job),
            (SchemaVersionsRoutes.JobCursorField, JobCursor),
            (SchemaVersionsRoutes.SelectorEnvironmentField, SelectorEnvironment),
            (SchemaVersionsRoutes.SelectorServiceField, SelectorService),
            (SchemaVersionsRoutes.SelectorNameField, SelectorName),
            (SchemaVersionsRoutes.SelectorFromField, SelectorFromText),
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
            (SchemaVersionsRoutes.TenantField, Tenant),
            (SchemaVersionsRoutes.AcrossField, Section == SchemaVersionsRoutes.RolloutSection && Across ? SchemaVersionsRoutes.AcrossValue : null),
            (SchemaVersionsRoutes.JobField, Section == SchemaVersionsRoutes.JobsSection ? Job : null),
            (SchemaVersionsRoutes.JobCursorField, Section == SchemaVersionsRoutes.JobsSection ? JobCursor : null),
            (SchemaVersionsRoutes.SelectorEnvironmentField, Section == SchemaVersionsRoutes.JobsSection ? SelectorEnvironment : null),
            (SchemaVersionsRoutes.SelectorServiceField, Section == SchemaVersionsRoutes.JobsSection ? SelectorService : null),
            (SchemaVersionsRoutes.SelectorNameField, Section == SchemaVersionsRoutes.JobsSection ? SelectorName : null),
            (SchemaVersionsRoutes.SelectorFromField, Section == SchemaVersionsRoutes.JobsSection ? SelectorFromText : null));

    public SchemaVersionsState ToSection(string section) => this with { Section = section, DbCursor = string.Empty, JobCursor = string.Empty, Job = string.Empty };

    public SchemaVersionsState ToVersion(string name, int version) => this with { Name = name, Version = version };

    private static string Bounded(string value, int max) => value.Length <= max ? value : string.Empty;
}
