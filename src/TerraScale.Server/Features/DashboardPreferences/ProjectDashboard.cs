using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Tenancy;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.DashboardPreferences;

internal static class ProjectDashboard
{
    internal const string Type = "project";
    internal static readonly TenantDatabaseSpec Spec = new("views", "production", "dashboard");

    internal static string TenantId(string projectId) => TenantIdentity.TenantId(PlatformIdentity.ProjectId, Type, projectId);

    internal static string DatabaseId(string projectId) =>
        TenantIdentity.DatabaseId(PlatformIdentity.ProjectId, TenantId(projectId), Spec);

    internal static string Handle(string projectId) => TenantIdentity.DatabaseName(DatabaseId(projectId));

    internal static string Key(string projectId) => SystemStore.ProjectDbKey(PlatformIdentity.ProjectId, Handle(projectId));

    internal static bool Managed(DatabaseInfo info) =>
        PlatformIdentity.IsPlatformProject(info.ProjectId)
        && info.Tenant is { Name: "views", Service: "dashboard", Environment: "production" };

    internal static bool Matches(DatabaseInfo info, string projectId) =>
        Managed(info) && info.Tenant is { State: SystemStore.TenantReadyState } binding
        && binding.TenantId == TenantId(projectId) && info.Id == DatabaseId(projectId)
        && TenantAccess.Verify(PlatformIdentity.ProjectId, info) switch
        {
            VerifiedTenantBinding => true,
            OrdinaryDatabaseBinding or TenantBindingMismatch => false,
        };
}

public sealed partial class DashboardPreferencesStore
{
    private readonly SemaphoreSlim _cutover = new(1, 1);
    private volatile bool _legacy;
    internal bool Legacy => _legacy;

    private static SystemStorageError Frozen => new("Saved views are being migrated. Retry shortly.");

    private async ValueTask<SystemStorageError?> EnsureProjectAsync(string projectId, CancellationToken ct)
    {
        var existing = await systemStore.GetDatabaseByNameAsync(PlatformIdentity.ProjectId, ProjectDashboard.Handle(projectId), ct);
        return existing switch
        {
            DatabaseInfo db => await CheckProjectAsync(db, projectId, ct),
            SystemNotFound => await ReserveProjectAsync(projectId, ct),
            SystemStorageError error => error,
        };
    }

    private async ValueTask<SystemStorageError?> CheckProjectAsync(DatabaseInfo database, string projectId, CancellationToken ct)
    {
        if (!ProjectDashboard.Matches(database, projectId))
        {
            return new SystemStorageError("Invalid Dashboard database binding.");
        }

        return await systemStore.GetTenantAsync(PlatformIdentity.ProjectId, ProjectDashboard.TenantId(projectId), ct) switch
        {
            TenantInfo tenant when tenant.Type == ProjectDashboard.Type && tenant.ExternalId == projectId => null,
            TenantInfo or SystemNotFound => new SystemStorageError("Dashboard tenant does not match this project."),
            SystemStorageError error => error,
        };
    }

    private async ValueTask<SystemStorageError?> ReserveProjectAsync(string projectId, CancellationToken ct)
    {
        var source = await systemStore.GetProjectAsync(projectId, ct) switch
        {
            ProjectInfo project => project,
            SystemNotFound or SystemStorageError => null,
        };
        var platform = await systemStore.GetProjectAsync(PlatformIdentity.ProjectId, ct) switch
        {
            ProjectInfo project => project,
            SystemNotFound or SystemStorageError => null,
        };
        if (source is null || platform is null)
        {
            return new SystemStorageError("Dashboard project is unavailable.");
        }

        var configured = await catalog.GetSettingsAsync(platform.Id, ct) switch
        {
            TenancySettings current when PersonalTenants.HasConsoleSpec(current) => true,
            TenancySettings current => await catalog.UpdateSettingsAsync(platform, PersonalTenants.WithConsoleSpec(current), ct) switch
            {
                TenancySettings saved => PersonalTenants.HasConsoleSpec(saved),
                SystemValidation or SystemConflict or SystemStorageError => false,
            },
            SystemStorageError => false,
        };
        if (!configured)
        {
            return new SystemStorageError("Dashboard tenant settings are unavailable.");
        }

        var request = new EnsureTenantRequest(ProjectDashboard.Type, projectId, source.Name);
        return await catalog.EnsureTenantAsync(platform, request, ct) switch
        {
            TenantProvisioned saved when saved.Tenant.Id == ProjectDashboard.TenantId(projectId)
                && saved.Tenant.Type == ProjectDashboard.Type && saved.Tenant.ExternalId == projectId
                && saved.Databases.Any(db => ProjectDashboard.Matches(db, projectId)) => null,
            TenantProvisioned or TenancyNotEnabled or SystemValidation or SystemConflict or TenancyFeatureDisabled or PlanLimitExceeded =>
                new SystemStorageError("Could not reserve the project Dashboard database."),
            SystemStorageError error => error,
        };
    }
}
