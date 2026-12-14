using System.Text.Json.Serialization;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.DashboardPreferences;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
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

public sealed record DirectoryViewList(IReadOnlyList<DirectoryView> Items, string? DefaultViewId);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SaveDirectoryViewRequest(string? Name, DirectoryViewFilter? Filter = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SetDefaultDirectoryViewRequest(string? ViewId);

public sealed record DirectoryViewDefault(string ProjectId, string? ViewId);

public sealed record DatabasePin(string Database, DateTimeOffset PinnedAt);

public sealed record RecentDatabase(string Database, DateTimeOffset SelectedAt);

public sealed record DashboardPreferenceState(
    string ProjectId,
    IReadOnlyList<DatabasePin> Pins,
    IReadOnlyList<RecentDatabase> Recents,
    DirectoryViewFilter? Filter);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RecordRecentDatabaseRequest(string? Database);

public readonly record struct DashboardCaller(string ProjectId, string UserId, bool CanAccessTenants);

public readonly union DashboardAccessOutcome(DashboardCaller, AccessDenied);

public readonly record struct PreferencesUnreserved(string Message);

public readonly record struct PersonalDatabase(string EngineKey);

public readonly record struct DashboardSchemaReady;

public readonly record struct DirectoryViewRemoved(string Id);

public readonly record struct ValidatedView(string Name, DirectoryViewFilter Filter);

public readonly union DashboardSchemaOutcome(DashboardSchemaReady, SystemStorageError);

public readonly union PersonalDatabaseOutcome(PersonalDatabase, PreferencesUnreserved, SystemStorageError);

public readonly union ValidatedViewOutcome(ValidatedView, SystemValidation);

public readonly union ValidatedFilterOutcome(DirectoryViewFilter, SystemValidation);

public readonly union DirectoryViewListOutcome(DirectoryViewList, SystemStorageError);

public readonly union DirectoryViewLookupOutcome(DirectoryView, SystemNotFound, SystemStorageError);

public readonly union DirectoryViewSaveOutcome(DirectoryView, SystemNotFound, SystemConflict, SystemValidation, SystemStorageError);

public readonly union DirectoryViewRemoveOutcome(DirectoryViewRemoved, SystemNotFound, SystemStorageError);

public readonly union DirectoryDefaultOutcome(DirectoryViewDefault, SystemNotFound, SystemStorageError);

public readonly union PreferenceReadOutcome(DashboardPreferenceState, SystemStorageError);

public readonly union PreferenceWriteOutcome(DashboardPreferenceState, PreferencesUnreserved, SystemNotFound, SystemValidation, SystemStorageError);

public readonly union ProjectDatabaseCheckOutcome(DatabaseInfo, SystemNotFound, SystemValidation, SystemStorageError);

public readonly record struct PreferenceChanged;

public readonly union PreferenceChangeOutcome(PreferenceChanged, SystemValidation, SystemStorageError);

public readonly union PreferenceRowsOutcome(IReadOnlyList<StoredDocument>, SystemStorageError);
