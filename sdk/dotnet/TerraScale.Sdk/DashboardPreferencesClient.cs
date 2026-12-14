namespace TerraScale.Sdk;

public sealed partial class ProjectsClient
{
    public Task<DatabaseCapacityOutcome> GetDatabaseCapacityAsync(string projectId, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<DatabaseCapacity, DatabaseCapacityOutcome>(
            $"{DashboardPath(projectId)}/database-capacity",
            SdkWireJsonContext.Default.DatabaseCapacity,
            static body => body,
            cancellationToken);

    public Task<DirectoryViewListOutcome> ListDirectoryViewsAsync(string projectId, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<DirectoryViewList, DirectoryViewListOutcome>(
            $"{DashboardPath(projectId)}/views",
            SdkWireJsonContext.Default.DirectoryViewList,
            static body => body,
            cancellationToken);

    public Task<DirectoryViewOutcome> CreateDirectoryViewAsync(
        string projectId,
        string name,
        DirectoryViewFilter? filter = null,
        CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<SaveDirectoryViewRequest, DirectoryView, DirectoryViewOutcome>(
            HttpMethod.Post,
            $"{DashboardPath(projectId)}/views",
            new SaveDirectoryViewRequest(name, filter),
            SdkWireJsonContext.Default.SaveDirectoryViewRequest,
            SdkWireJsonContext.Default.DirectoryView,
            static body => body,
            cancellationToken);

    public Task<DirectoryViewOutcome> UpdateDirectoryViewAsync(
        string projectId,
        string viewId,
        string name,
        DirectoryViewFilter? filter = null,
        CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<SaveDirectoryViewRequest, DirectoryView, DirectoryViewOutcome>(
            HttpMethod.Put,
            $"{DashboardPath(projectId)}/views/{SdkPath.Segment(viewId)}",
            new SaveDirectoryViewRequest(name, filter),
            SdkWireJsonContext.Default.SaveDirectoryViewRequest,
            SdkWireJsonContext.Default.DirectoryView,
            static body => body,
            cancellationToken);

    public Task<DeleteDirectoryViewOutcome> DeleteDirectoryViewAsync(string projectId, string viewId, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<DeletedResponse, DeleteDirectoryViewOutcome>(
            $"{DashboardPath(projectId)}/views/{SdkPath.Segment(viewId)}",
            SdkWireJsonContext.Default.DeletedResponse,
            static body => body,
            cancellationToken);

    public Task<DirectoryViewDefaultOutcome> SetDefaultDirectoryViewAsync(string projectId, string viewId, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<SetDefaultDirectoryViewRequest, DirectoryViewDefault, DirectoryViewDefaultOutcome>(
            HttpMethod.Put,
            $"{DashboardPath(projectId)}/default-view",
            new SetDefaultDirectoryViewRequest(viewId),
            SdkWireJsonContext.Default.SetDefaultDirectoryViewRequest,
            SdkWireJsonContext.Default.DirectoryViewDefault,
            static body => body,
            cancellationToken);

    public Task<DirectoryViewDefaultOutcome> ClearDefaultDirectoryViewAsync(string projectId, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<DirectoryViewDefault, DirectoryViewDefaultOutcome>(
            $"{DashboardPath(projectId)}/default-view",
            SdkWireJsonContext.Default.DirectoryViewDefault,
            static body => body,
            cancellationToken);

    public Task<DashboardPreferencesOutcome> GetDashboardPreferencesAsync(string projectId, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<DashboardPreferenceState, DashboardPreferencesOutcome>(
            $"{DashboardPath(projectId)}/preferences",
            SdkWireJsonContext.Default.DashboardPreferenceState,
            static body => body,
            cancellationToken);

    public Task<DashboardPreferencesOutcome> PinDatabaseAsync(string projectId, string database, CancellationToken cancellationToken = default) =>
        _transport.SendJsonAsync<DashboardPreferenceState, DashboardPreferencesOutcome>(
            HttpMethod.Put,
            $"{DashboardPath(projectId)}/preferences/pins/{SdkPath.Segment(database)}",
            null,
            SdkWireJsonContext.Default.DashboardPreferenceState,
            static body => body,
            cancellationToken);

    public Task<DashboardPreferencesOutcome> UnpinDatabaseAsync(string projectId, string database, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<DashboardPreferenceState, DashboardPreferencesOutcome>(
            $"{DashboardPath(projectId)}/preferences/pins/{SdkPath.Segment(database)}",
            SdkWireJsonContext.Default.DashboardPreferenceState,
            static body => body,
            cancellationToken);

    public Task<DashboardPreferencesOutcome> RecordRecentDatabaseAsync(string projectId, string database, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<RecordRecentDatabaseRequest, DashboardPreferenceState, DashboardPreferencesOutcome>(
            HttpMethod.Post,
            $"{DashboardPath(projectId)}/preferences/recents",
            new RecordRecentDatabaseRequest(database),
            SdkWireJsonContext.Default.RecordRecentDatabaseRequest,
            SdkWireJsonContext.Default.DashboardPreferenceState,
            static body => body,
            cancellationToken);

    public Task<DashboardPreferencesOutcome> ClearRecentDatabasesAsync(string projectId, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<DashboardPreferenceState, DashboardPreferencesOutcome>(
            $"{DashboardPath(projectId)}/preferences/recents",
            SdkWireJsonContext.Default.DashboardPreferenceState,
            static body => body,
            cancellationToken);

    public Task<DashboardPreferencesOutcome> SetDirectoryFilterAsync(
        string projectId,
        DirectoryViewFilter filter,
        CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<DirectoryViewFilter, DashboardPreferenceState, DashboardPreferencesOutcome>(
            HttpMethod.Put,
            $"{DashboardPath(projectId)}/preferences/filter",
            filter,
            SdkWireJsonContext.Default.DirectoryViewFilter,
            SdkWireJsonContext.Default.DashboardPreferenceState,
            static body => body,
            cancellationToken);

    public Task<DashboardPreferencesOutcome> ClearDirectoryFilterAsync(string projectId, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<DashboardPreferenceState, DashboardPreferencesOutcome>(
            $"{DashboardPath(projectId)}/preferences/filter",
            SdkWireJsonContext.Default.DashboardPreferenceState,
            static body => body,
            cancellationToken);

    private static string DashboardPath(string projectId) => $"{ProjectPath(projectId)}/dashboard";
}
