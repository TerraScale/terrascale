using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Databases.SchemaVersions;
using TerraScale.Server.Features.Tenancy;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting;

internal sealed class AppPersonalDatabases(
    TenantCatalog catalog,
    PersonalProvisioning provisioning,
    SchemaRolloutService rollouts,
    SystemStore store,
    ServerConfig config)
{
    private static readonly HostingError Disabled = new(409, "personal_databases_disabled",
        "Turn on personal databases with a main database for each person before binding a release to @personal.");
    private static readonly HostingError Unavailable = new(409, "database_unavailable", "The release needs its original project database.");
    private static readonly HostingError Blocked = new(409, "personal_database_blocked", "Your personal data cannot be prepared right now.");
    private static readonly HostingError Pending = new(503, "personal_database_pending", "Your personal data is still being prepared. Try again shortly.");
    private static readonly HostingError SchemaBlocked = new(409, "schema_activation_blocked", "Your personal data needs a reviewed schema update before changes.");
    private static readonly HostingError SchemaFailed = new(503, TenantDatabaseActivation.FailedCode, "Your personal data could not be updated. Nothing was saved.");

    public async ValueTask<HostingResult> CheckAsync(AppKey key, CancellationToken ct)
    {
        if (PlatformIdentity.IsPlatformProject(key.ProjectId))
        {
            return Unavailable;
        }
        return await catalog.GetSettingsAsync(key.ProjectId, ct) switch
        {
            TenancySettings settings when HasMain(settings) => new HostingSuccess(),
            TenancySettings => Disabled,
            SystemStorageError => HostingError.Storage(),
        };
    }

    public async ValueTask<AppLocationResult> ResolveAsync(AppKey key, string userId, bool write, CancellationToken ct)
    {
        if (PlatformIdentity.IsPlatformProject(key.ProjectId) || !AppUrlRules.IsId(userId))
        {
            return Unavailable;
        }
        return await store.GetProjectAsync(key.ProjectId, ct) switch
        {
            ProjectInfo project when project.Id == key.ProjectId => await LookupAsync(project, key, userId, write, ct),
            ProjectInfo or SystemNotFound => HostingError.Missing(),
            SystemStorageError => HostingError.Storage(),
        };
    }

    private async ValueTask<AppLocationResult> LookupAsync(ProjectInfo project, AppKey key, string userId, bool write, CancellationToken ct) =>
        await provisioning.GetDatabaseAsync(project, new PersonalDatabaseQuery(key.Name, userId), ct) switch
        {
            DatabaseInfo database when await OwnedAsync(database, key, userId, ct) => write
                ? await ActivateAsync(database, ct)
                : Locate(database),
            DatabaseInfo => Unavailable,
            PersonalDatabasesDisabled => Disabled,
            PersonalDatabaseBlocked => Blocked,
            PersonalDatabasePending or SystemNotFound => Pending,
            SystemValidation => Unavailable,
            SystemStorageError => HostingError.Storage(),
        };

    private async ValueTask<bool> OwnedAsync(DatabaseInfo database, AppKey key, string userId, CancellationToken ct) =>
        database.ProjectId == key.ProjectId
        && !database.IsPlatform
        && !PlatformIdentity.IsProtectedDatabase(key.ProjectId, database.Name)
        && DatabaseRegions.AllowsRegion(database.Regions, config.Region)
        && TenantAccess.Verify(key.ProjectId, database) is VerifiedTenantBinding bound
        && await store.FindPersonalTenantAsync(key.ProjectId, TenantIdentity.PersonalExternalId(key.Id, userId), ct) is TenantInfo tenant
        && bound.Binding.TenantId == tenant.Id;

    private static AppDatabaseLocation Locate(DatabaseInfo database) =>
        new(database.Id, SystemStore.ResolveEngineKey(database.ProjectId, database.Name));

    private async ValueTask<AppLocationResult> ActivateAsync(DatabaseInfo database, CancellationToken ct) =>
        await rollouts.EnsureBeforeWriteAsync(database, ct) switch
        {
            SchemaTemplateNotBound or SchemaTemplateCurrent or SchemaTemplateApplied => Locate(database),
            SchemaTemplateBlocked => SchemaBlocked,
            SchemaTemplateFailed => SchemaFailed,
        };

    private static bool HasMain(TenancySettings settings) =>
        settings.PersonalDatabases
        && settings.Types.FirstOrDefault(static type => type.Key == TenancyRules.PersonType) is { } person
        && (person.Databases ?? []).Any(static spec =>
            spec.Name == PersonalProvisioning.DefaultDatabaseName
            && spec.Environment == TenancyRules.DefaultEnvironment
            && spec.Service == TenancyRules.DefaultService);
}
