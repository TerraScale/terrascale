using System.Globalization;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.Models;

public readonly record struct DirectoryBadge(string Label, string Tone, string? Detail = null);

public sealed record DirectoryRow(DatabaseDirectoryEntry Entry)
{
    public DatabaseInfo Info => Entry.Database;

    public string Name => Info.Name;

    public TenantDatabaseBinding? Binding => Info.Tenant;

    public string Label => Binding?.Name is { Length: > 0 } friendly ? friendly : Info.Name;

    public bool HasTraffic => Entry.Requests is not null;

    public long Requests => Entry.Requests ?? 0;

    public long Errors => Entry.Errors ?? 0;

    public double? ErrorRate => Entry.Requests is > 0 && Entry.Errors is { } errors ? errors / (double)Entry.Requests.Value : null;

    public string ErrorTone => ErrorRate switch
    {
        >= 0.05 => DashboardTones.Danger,
        > 0 => DashboardTones.Warn,
        _ => DashboardTones.Muted,
    };

    public bool Cold => string.Equals(Entry.Tier, StorageTiers.Cold, StringComparison.Ordinal);

    public DirectoryBadge Tier => Entry.Tier switch
    {
        { Length: > 0 } tier => new DirectoryBadge(StorageText.Tier(tier), StorageText.TierTone(tier)),
        _ => new DirectoryBadge("Unknown", DashboardTones.Muted, "Storage tier could not be read for this database."),
    };

    public string? TenantName => Entry.TenantDisplayName is { Length: > 0 } name ? name : null;

    public DirectoryBadge Storage => (Entry.StorageState, Entry.StorageBytes) switch
    {
        (StorageStates.Empty, _) => new DirectoryBadge("Empty", DashboardTones.Muted, "No documents have been written yet."),
        (StorageStates.Unavailable, _) => new DirectoryBadge("Unavailable", DashboardTones.Muted, "Storage could not be measured right now."),
        (StorageStates.Remote, { } bytes) => new DirectoryBadge($"{DashboardFormat.Bytes(bytes)} remote", DashboardTones.Info, "Measured from the snapshot in object storage."),
        (StorageStates.Remote, null) => new DirectoryBadge("In object storage", DashboardTones.Info, "Stored as a snapshot. Size is measured when it returns to active storage."),
        (_, { } bytes) when Cold => new DirectoryBadge($"{DashboardFormat.Bytes(bytes)} compressed", DashboardTones.Ok),
        (_, { } bytes) => new DirectoryBadge(DashboardFormat.Bytes(bytes), DashboardTones.Ok),
        (_, null) => new DirectoryBadge("Not measured", DashboardTones.Muted, "Storage has not been measured for this database yet."),
    };

    public bool StorageKnown => Entry.StorageBytes is not null || Entry.StorageState == StorageStates.Empty;

    public DirectoryBadge? Setup => Binding switch
    {
        null => null,
        { State: SetupStates.Ready } => new DirectoryBadge(SetupStates.Label(SetupStates.Ready), DashboardTones.Ok),
        { State: SetupStates.Pending, Template.Length: > 0 } => new DirectoryBadge(SetupStates.Label(SetupStates.Pending), DashboardTones.Info, "The first write applies the pinned schema."),
        { State: SetupStates.Pending } => new DirectoryBadge("Setting up", DashboardTones.Info, "The database is being created."),
        { State: SetupStates.Blocked } => new DirectoryBadge(SetupStates.Label(SetupStates.Blocked), DashboardTones.Warn, "Preview the rollout to review changes that need attention."),
        { State: SetupStates.Failed } => new DirectoryBadge(SetupStates.Label(SetupStates.Failed), DashboardTones.Danger, "Retry the schema rollout to finish setup."),
        { } other => new DirectoryBadge("Unknown setup", DashboardTones.Muted, $"Setup state '{other.State}' is not recognized."),
    };

    public bool NeedsRetry => Binding is { State: SetupStates.Failed, Template.Length: > 0, Version: > 0 };
}

public static class StorageStates
{
    public const string Measured = "measured";
    public const string Remote = "remote";
    public const string Unavailable = "unavailable";
    public const string Empty = "empty";
}

public sealed record DirectoryGroup(string Environment, string Service, IReadOnlyList<DirectoryRow> Rows)
{
    public string Title => $"{Environment} · {Service}";
}

public sealed record DirectoryPage(IReadOnlyList<DirectoryRow> Rows, string? NextCursor, long? Total, DashboardError? Error)
{
    public static DirectoryPage Failed(DashboardError error) => new([], null, null, error);

    public IReadOnlyList<DirectoryGroup> Groups =>
    [
        .. Rows
            .GroupBy(static row => (row.Binding?.Environment ?? string.Empty, row.Binding?.Service ?? string.Empty))
            .Select(static group => new DirectoryGroup(group.Key.Item1, group.Key.Item2, [.. group])),
    ];
}

public sealed record TenantMatches(IReadOnlyList<TenantInfo> Tenants, bool More, DashboardError? Error);

public sealed record DirectoryMatches(TenantMatches? Tenants, DirectoryPage? Databases)
{
    public bool Any => Tenants is { Tenants.Count: > 0 } || Databases is { Rows.Count: > 0 };

    public bool Searched => Tenants is not null || Databases is not null;
}

public readonly record struct StandardListing(DirectoryPage Page)
{
    public DirectoryMatches? Matches { get; init; }
}

public readonly record struct TenantListing(IReadOnlyList<TenantInfo> Tenants, string? NextCursor, DashboardError? Error)
{
    public DirectoryPage? Databases { get; init; }
}

public readonly record struct TenantDatabases(TenantInfo Tenant, DirectoryPage Page, IReadOnlyList<SchemaTemplateInfo> Templates);

public readonly record struct SchemaListing(SchemaVersionsModel Schemas);

public readonly record struct DatabaseOpened(
    DatabaseInfo Info,
    DatabaseDetail Detail,
    TenantInfo? Tenant,
    bool TenantHasSiblings,
    IReadOnlyList<SchemaTemplateInfo> Templates);

public readonly union DatabasesContent(StandardListing, TenantListing, TenantDatabases, SchemaListing, DatabaseOpened);

public sealed record TenancyState(TenancySettings? Settings, DashboardError? Error)
{
    public const int MaxTypes = 16;
    public const int MaxFields = 32;
    public const int MaxDefaultDatabases = 8;

    public static TenancyState Unknown { get; } = new(null, null);

    public bool Enabled => Settings is { Types.Count: > 0 };

    public bool Readable => Settings is not null;

    public IReadOnlyList<TenantTypeDefinition> Types => Settings?.Types ?? [];

    public string TypePlural(string key) => TypeLabel(key) switch
    {
        "Person" => "People",
        var label when label.EndsWith('y') && !label.EndsWith("ey", StringComparison.Ordinal) => $"{label[..^1]}ies",
        var label when label.EndsWith('s') => label,
        var label => $"{label}s",
    };

    public static string TypeIcon(string key) => key == "person" ? "UserRound" : "Users";

    public TenantTypeDefinition? Type(string key) =>
        Types.FirstOrDefault(type => string.Equals(type.Key, key, StringComparison.Ordinal));

    public string TypeLabel(string key) => Type(key)?.Label is { Length: > 0 } label ? label : BuiltInLabel(key);

    public static string BuiltInLabel(string key) => key switch
    {
        "person" => "Person",
        "organization" => "Organization",
        { Length: > 0 } custom => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(custom.Replace('_', ' ')),
        _ => "Tenant",
    };
}

public sealed record DirectoryShortcut(string Database, DateTimeOffset At, bool Pinned)
{
    public string Label => DatabasesRoutes.ShortHandle(Database);

    public bool TenantDatabase => DatabasesRoutes.IsTenantHandle(Database);
}

public sealed record DirectoryPreferences(DashboardPreferenceState? State, DirectoryViewList? Views)
{
    public static DirectoryPreferences Unavailable { get; } = new(null, null);

    public bool Available => State is not null;

    public bool IsPinned(string database) =>
        State?.Pins.Any(pin => string.Equals(pin.Database, database, StringComparison.Ordinal)) is true;

    public IReadOnlyList<DirectoryShortcut> Pins =>
        [.. (State?.Pins ?? []).OrderByDescending(static pin => pin.PinnedAt).Select(static pin => new DirectoryShortcut(pin.Database, pin.PinnedAt, true))];

    public IReadOnlyList<DirectoryShortcut> Recents =>
    [
        .. (State?.Recents ?? [])
            .Where(recent => !IsPinned(recent.Database))
            .OrderByDescending(static recent => recent.SelectedAt)
            .Take(6)
            .Select(static recent => new DirectoryShortcut(recent.Database, recent.SelectedAt, false)),
    ];

    public IReadOnlyList<DirectoryView> SavedViews => Views?.Items ?? [];

    public string? DefaultViewId => Views?.DefaultViewId;

    public DirectoryView? DefaultView =>
        DefaultViewId is { Length: > 0 } id ? SavedViews.FirstOrDefault(view => string.Equals(view.Id, id, StringComparison.Ordinal)) : null;

    public DirectoryView? Matching(DatabasesQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return SavedViews.FirstOrDefault(view =>
            string.Equals(view.Filter.Search ?? string.Empty, query.Search, StringComparison.Ordinal)
            && string.Equals(view.Filter.TenantId ?? string.Empty, query.Tenant, StringComparison.Ordinal)
            && (query.Search.Length > 0 || query.Tenant.Length > 0));
    }
}

public sealed record DirectoryCapacity(DatabaseCapacity? Quota)
{
    public bool Known => Quota?.Used is not null;

    public long Databases => Quota?.Used ?? 0;

    public long? DatabaseLimit => Quota?.Limit;

    public double? DatabaseRatio => DatabaseLimit is > 0 and var limit ? Databases / (double)limit : null;

    public bool AtDatabaseLimit => DatabaseRatio is >= 1;

    public long? Standard => Quota?.Standard;

    public long? TenantDatabases => Quota?.Tenant;

    public long? People => Quota?.People;

    public long? Personal => Quota?.Personal;

    public string Breakdown => (Standard, TenantDatabases) switch
    {
        ({ } standard, { } tenant) => $"{DashboardFormat.Count(standard)} standard · {DashboardFormat.Count(tenant)} tenant",
        ({ } standard, null) => $"{DashboardFormat.Count(standard)} standard",
        _ => DatabaseLimit is null ? "No plan limit" : "Standard and tenant databases",
    };

    public string? DatabaseHint => (DatabaseLimit, DatabaseRatio) switch
    {
        ({ } limit, >= 1) => $"This project uses all {DashboardFormat.Count(limit)} databases in its plan. Delete one or upgrade before creating another.",
        ({ } limit, >= 0.8) => $"{DashboardFormat.Count(Databases)} of {DashboardFormat.Count(limit)} databases used. Each tenant database counts toward this limit.",
        ({ } limit, _) => $"{DashboardFormat.Count(Databases)} of {DashboardFormat.Count(limit)} databases used.",
        (null, _) when Known => $"{DashboardFormat.Count(Databases)} databases in this project.",
        (null, _) => null,
    };
}
