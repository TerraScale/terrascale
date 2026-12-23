namespace TerraScale;

public sealed record DirectoryViewFilter(
    string? Search = null,
    string? TenantId = null,
    string? Environment = null,
    string? Service = null);

public sealed record DirectoryView(
    string Id,
    string ProjectId,
    string Name,
    DirectoryViewFilter Filter,
    string CreatedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record DatabaseCapacity(
    long? Used,
    long? Limit,
    long? Standard = null,
    long? Tenant = null,
    long? People = null,
    long? Personal = null,
    long? Tenants = null);

public readonly union DatabaseCapacityOutcome(DatabaseCapacity, ApiFailure) : ISdkOutcome<DatabaseCapacityOutcome>
{
    static DatabaseCapacityOutcome ISdkOutcome<DatabaseCapacityOutcome>.FromFailure(ApiFailure failure) => failure;
}

public sealed record DirectoryViewList(IReadOnlyList<DirectoryView> Items, string? DefaultViewId);

public sealed record SaveDirectoryViewRequest(string Name, DirectoryViewFilter? Filter = null);

public sealed record SetDefaultDirectoryViewRequest(string ViewId);

public sealed record DirectoryViewDefault(string ProjectId, string? ViewId);

public sealed record DatabasePin(string Database, DateTimeOffset PinnedAt);

public sealed record RecentDatabase(string Database, DateTimeOffset SelectedAt);

public sealed record DashboardPreferenceState(
    string ProjectId,
    IReadOnlyList<DatabasePin> Pins,
    IReadOnlyList<RecentDatabase> Recents,
    DirectoryViewFilter? Filter);

public sealed record RecordRecentDatabaseRequest(string Database);

public readonly union DirectoryViewListOutcome(DirectoryViewList, ApiFailure) : ISdkOutcome<DirectoryViewListOutcome>
{
    static DirectoryViewListOutcome ISdkOutcome<DirectoryViewListOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union DirectoryViewOutcome(DirectoryView, ApiFailure) : ISdkOutcome<DirectoryViewOutcome>
{
    static DirectoryViewOutcome ISdkOutcome<DirectoryViewOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union DeleteDirectoryViewOutcome(DeletedResponse, ApiFailure) : ISdkOutcome<DeleteDirectoryViewOutcome>
{
    static DeleteDirectoryViewOutcome ISdkOutcome<DeleteDirectoryViewOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union DirectoryViewDefaultOutcome(DirectoryViewDefault, ApiFailure) : ISdkOutcome<DirectoryViewDefaultOutcome>
{
    static DirectoryViewDefaultOutcome ISdkOutcome<DirectoryViewDefaultOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union DashboardPreferencesOutcome(DashboardPreferenceState, ApiFailure) : ISdkOutcome<DashboardPreferencesOutcome>
{
    static DashboardPreferencesOutcome ISdkOutcome<DashboardPreferencesOutcome>.FromFailure(ApiFailure failure) => failure;
}
