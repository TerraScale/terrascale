using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.Models;

public sealed record SchemaVersionRow(SchemaTemplateInfo Info, bool Latest);

public sealed record SchemaDraftView(
    SchemaTemplateRequest Template,
    int Active,
    int Revision,
    string Source,
    IReadOnlyList<string> Issues,
    string? Notice = null,
    string? JsonError = null,
    bool JsonMode = false)
{
    public CreateCollectionRequest? ActiveCollection =>
        Active >= 0 && Active < Template.Collections.Count ? Template.Collections[Active] : null;

    public bool ActiveFitsVisual => ActiveCollection is not { } collection || SchemaDraftRules.FitsVisual(collection);

    public bool Ready => Issues.Count == 0;
}

public sealed record SchemaPilotView(
    TenantInfo? Tenant,
    IReadOnlyList<TenantInfo> TenantMatches,
    IReadOnlyList<DatabaseDirectoryEntry> Databases,
    string? NextCursor,
    long? Total,
    DashboardError? Error);

public sealed record SchemaRolloutView(
    string Template,
    int Version,
    bool Preview,
    IReadOnlyList<string> Requested,
    IReadOnlyList<SchemaRolloutItem> Items,
    bool Running,
    DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt)
{
    public int Done => Items.Count;

    public int Total => Requested.Count;

    public int Count(string state) => Items.Count(item => string.Equals(item.State, state, StringComparison.Ordinal));

    public IReadOnlyList<string> Failed =>
        [.. Items.Where(static item => item.State == SchemaRolloutStateNames.Failed).Select(static item => item.Database)];

    public IReadOnlyList<string> Eligible =>
        [.. Items.Where(static item => item.State is SchemaRolloutStateNames.Planned or SchemaRolloutStateNames.Pending).Select(static item => item.Database)];

    public int Percent => Total == 0 ? 0 : (int)Math.Round(Done * 100.0 / Total);
}

public static class SchemaRolloutStateNames
{
    public const string Current = "current";
    public const string Planned = "planned";
    public const string Applied = "applied";
    public const string Pending = "pending";
    public const string Blocked = "blocked";
    public const string Failed = "failed";

    public static IReadOnlyList<string> Ordered { get; } = [Planned, Pending, Applied, Current, Blocked, Failed];

    public static string Label(string state) => state switch
    {
        Current => "Up to date",
        Planned => "Ready to apply",
        Applied => "Applied",
        Pending => "On first write",
        Blocked => "Needs review",
        Failed => "Failed",
        string => state,
    };

    public static string Tone(string state) => state switch
    {
        Current => DashboardTones.Muted,
        Planned => DashboardTones.Info,
        Applied => DashboardTones.Ok,
        Pending => DashboardTones.Accent,
        Blocked => DashboardTones.Warn,
        Failed => DashboardTones.Danger,
        string => DashboardTones.Muted,
    };
}

public readonly record struct SchemaStepLine(string Text);

public readonly record struct SchemaBackfillLine(string Text);

public readonly record struct SchemaBlockerLine(string Text);

public readonly record struct SchemaKeepLine(string Text);

public readonly union SchemaChangeLine(SchemaStepLine, SchemaBackfillLine, SchemaBlockerLine, SchemaKeepLine)
{
    public static SchemaChangeLine Parse(string raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        if (raw.StartsWith("blocked: ", StringComparison.Ordinal))
        {
            return new SchemaBlockerLine(raw["blocked: ".Length..]);
        }

        if (raw.StartsWith("keep: ", StringComparison.Ordinal))
        {
            return new SchemaKeepLine(raw["keep: ".Length..]);
        }

        return raw.Contains("with a default value", StringComparison.Ordinal)
            || raw.StartsWith("create unique index", StringComparison.Ordinal)
            || raw.StartsWith("create index", StringComparison.Ordinal)
            ? new SchemaBackfillLine(raw)
            : new SchemaStepLine(raw);
    }
}

public sealed record SchemaVersionsModel(
    string ProjectId,
    SchemaVersionsState State,
    IReadOnlyList<SchemaVersionRow> Versions,
    string? VersionsNextCursor,
    SchemaTemplateInfo? Selected,
    SchemaDraftView? Draft,
    SchemaPilotView? Pilot,
    SchemaRolloutView? Rollout,
    IReadOnlyList<DatabaseInfo> SchemaSources,
    DashboardError? Error,
    TenantInfo? ActiveTenant,
    SchemaJobsView? Jobs = null)
{
    public string Url(SchemaVersionsState state) => state.Url(ProjectId);

    public string SectionUrl(string section) => State.ToSection(section).Url(ProjectId);

    public string VersionUrl(SchemaTemplateInfo info, string? section = null)
    {
        ArgumentNullException.ThrowIfNull(info);
        return (State.ToVersion(info.Name, info.Version) with { Section = section ?? State.Section, DbCursor = string.Empty }).Url(ProjectId);
    }

    public string ActionUrl(string action) => SchemaVersionsRoutes.ActionUrl(ProjectId, action);

    public string Busy(string action, params ReadOnlySpan<string?> keys) => SchemaVersionsRoutes.Busy(ProjectId, action, keys);

    public int NextVersion(string name)
    {
        var latest = Versions.Where(row => string.Equals(row.Info.Name, name, StringComparison.Ordinal)).Select(static row => row.Info.Version).DefaultIfEmpty(0).Max();
        if (Selected is { } selected && string.Equals(selected.Name, name, StringComparison.Ordinal))
        {
            latest = Math.Max(latest, selected.Version);
        }

        return Math.Min(latest + 1, 1_000_000);
    }
}
