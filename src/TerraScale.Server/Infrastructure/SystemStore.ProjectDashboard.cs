using TerraScale.Engine;
using TerraScale.Server.Features.DashboardPreferences;

namespace TerraScale.Server.Infrastructure;

public sealed partial class SystemStore
{
    private async ValueTask<DatabaseDeleteOutcome> DeleteProjectDashboardAsync(string projectId, CancellationToken ct)
    {
        if (!PlatformStorage.IsSplit)
        {
            return true;
        }

        var platform = PlatformIdentity.ProjectId;
        using var gate = await _projectDatabaseGates.AcquireAsync(platform, ct);
        var lookup = await GetDatabaseByNameSlowAsync(platform, ProjectDashboard.Handle(projectId), ct);
        DatabaseDeleteOutcome removed = lookup switch
        {
            DatabaseInfo info when ProjectDashboard.Matches(info, projectId) => await RemoveDatabaseAsync(platform, info, ct),
            DatabaseInfo => new SystemConflict("Project Dashboard binding does not match."),
            SystemNotFound => true,
            SystemStorageError error => error,
        };
        if (removed is not bool)
        {
            return removed;
        }

        var tenantId = ProjectDashboard.TenantId(projectId);
        return await GetTenantAsync(platform, tenantId, ct) switch
        {
            TenantInfo tenant when tenant.Type == ProjectDashboard.Type && tenant.ExternalId == projectId =>
                await engine.DeleteDocumentAsync(SystemDb, TenantsCol, tenantId, ct) switch
                {
                    DocumentDeleted or DocumentNotFound => true,
                    CollectionNotFound missing => new SystemStorageError(missing.Name),
                    ForeignKeyFailure failure => new SystemStorageError(failure.Detail),
                    StorageFailure failure => new SystemStorageError(failure.Detail),
                },
            TenantInfo => new SystemConflict("Project Dashboard tenant does not match."),
            SystemNotFound => true,
            SystemStorageError error => error,
        };
    }
}
