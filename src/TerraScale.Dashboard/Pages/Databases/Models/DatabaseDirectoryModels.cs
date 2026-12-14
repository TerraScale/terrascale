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

    public string StorageLabel => Entry.StorageBytes switch
    {
        { } bytes when Cold => $"{DashboardFormat.Bytes(bytes)} compressed",
        { } bytes => DashboardFormat.Bytes(bytes),
        null => "Unknown",
    };

    public DirectoryBadge? Setup => Binding switch
    {
        null => null,
        { State: "ready" } => new DirectoryBadge("Ready", DashboardTones.Ok),
        { State: "pending" } => new DirectoryBadge("Awaiting first write", DashboardTones.Info, "The first write applies the pinned schema."),
        { State: "blocked" } => new DirectoryBadge("Review schema", DashboardTones.Warn, "Preview the rollout to review changes that need attention."),
        { State: "failed" } => new DirectoryBadge("Setup failed", DashboardTones.Danger, "Retry the schema rollout to finish setup."),
        { } other => new DirectoryBadge("Unknown", DashboardTones.Muted, $"Setup state '{other.State}' is not recognized."),
    };

    public bool NeedsRetry => Binding is { State: "failed", Template.Length: > 0, Version: > 0 };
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

public readonly record struct StandardListing(DirectoryPage Page);

public readonly record struct TenantListing(IReadOnlyList<TenantInfo> Tenants, string? NextCursor, DashboardError? Error);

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

    public string? DatabaseHint => (DatabaseLimit, DatabaseRatio) switch
    {
        ({ } limit, >= 1) => $"This project uses all {DashboardFormat.Count(limit)} databases in its plan. Delete one or upgrade before creating another.",
        ({ } limit, >= 0.8) => $"{DashboardFormat.Count(Databases)} of {DashboardFormat.Count(limit)} databases used. Each tenant database counts toward this limit.",
        ({ } limit, _) => $"{DashboardFormat.Count(Databases)} of {DashboardFormat.Count(limit)} databases used.",
        (null, _) when Known => $"{DashboardFormat.Count(Databases)} databases in this project.",
        (null, _) => null,
    };
}
