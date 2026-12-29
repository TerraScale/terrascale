using TerraScale.Engine;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Hosting.Identity;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Features.Tenancy;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Data;

public sealed record AppDataTarget(
    string BindingName,
    DatabaseInfo Database,
    string EngineKey,
    AppAccess Access,
    string OwnerId,
    TenantDatabaseBinding? Tenant = null);

public readonly union AppDataTargetResult(AppDataTarget, HostFailure);

public sealed record AppTenantResolved(
    string TenantId,
    string ExternalId,
    string BindingName,
    AppDataTarget Target);

public readonly union AppTenantResolveResult(AppTenantResolved, HostFailure);

public sealed class AppDataTargets(
    SystemStore systemStore,
    DatabaseCatchUp catchUp,
    AppTenants tenants,
    ServerConfig config)
{
    public const string DefaultBinding = "main";
    public const string DefaultTenantBinding = "tenant";
    private const string DefaultTenantDatabaseName = "main";

    private readonly union ProjectResolveOutcome(ProjectInfo, HostFailure);

    public async ValueTask<AppDataTargetResult> ResolveAsync(
        AppInvocation invocation,
        string? bindingName,
        bool write,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        if (cancellationToken.IsCancellationRequested)
        {
            return HostFailure.Timeout();
        }

        var name = bindingName ?? DefaultBinding;
        if (string.IsNullOrWhiteSpace(name))
        {
            return HostFailure.Invalid("Database binding name is invalid.");
        }

        if (!invocation.Manifest.Databases.TryGetValue(name, out var binding))
        {
            return HostFailure.Forbidden("The requested database binding is not declared in the app manifest.");
        }

        if (write && binding.Access != AppAccess.Write)
        {
            return HostFailure.Forbidden("This database binding is read-only.");
        }

        return await ResolveProjectAsync(invocation.Key.ProjectId, cancellationToken).ConfigureAwait(false) switch
        {
            HostFailure failure => failure,
            ProjectInfo project when binding.Tenant => await ResolveTenantBindingAsync(invocation, project, name, binding, cancellationToken).ConfigureAwait(false),
            ProjectInfo project => await ResolveOrdinaryBindingAsync(project, name, binding, cancellationToken).ConfigureAwait(false),
        };
    }

    public async ValueTask<AppTenantResolveResult> ResolveTenantAsync(
        AppInvocation invocation,
        string? bindingName,
        string? externalId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        if (cancellationToken.IsCancellationRequested)
        {
            return HostFailure.Timeout();
        }

        var name = bindingName ?? DefaultTenantBinding;
        if (string.IsNullOrWhiteSpace(name))
        {
            return HostFailure.Invalid("Database binding name is invalid.");
        }

        if (!invocation.Manifest.Databases.TryGetValue(name, out var binding) || !binding.Tenant)
        {
            return HostFailure.Forbidden("The requested tenant database binding is not declared in the app manifest.");
        }

        return await ResolveProjectAsync(invocation.Key.ProjectId, cancellationToken).ConfigureAwait(false) switch
        {
            HostFailure failure => failure,
            ProjectInfo project => await SelectAndResolveTenantDatabaseAsync(invocation, project, name, binding, externalId, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<AppTenantResolveResult> SelectAndResolveTenantDatabaseAsync(
        AppInvocation invocation,
        ProjectInfo project,
        string bindingName,
        AppDatabaseBinding binding,
        string? externalId,
        CancellationToken cancellationToken)
    {
        var previousSelected = invocation.SelectedTenant;
        return await tenants.SelectAsync(invocation, externalId, cancellationToken).ConfigureAwait(false) switch
        {
            HostFailure failure => failure,
            AppTenant selected => await ResolveSelectedTenantDatabaseAsync(invocation, previousSelected, project, selected, bindingName, binding, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<AppTenantResolveResult> ResolveSelectedTenantDatabaseAsync(
        AppInvocation invocation,
        string? previousSelected,
        ProjectInfo project,
        AppTenant selected,
        string bindingName,
        AppDatabaseBinding binding,
        CancellationToken cancellationToken)
    {
        var targetOutcome = await ResolveTenantDatabaseAsync(project, selected.Id, bindingName, binding, cancellationToken).ConfigureAwait(false);
        return targetOutcome switch
        {
            AppDataTarget target => new AppTenantResolved(selected.Id, selected.ExternalId, bindingName, target),
            HostFailure failure => RevertSelection(invocation, previousSelected, failure),
        };
    }

    private static AppTenantResolveResult RevertSelection(AppInvocation invocation, string? previousSelected, HostFailure failure)
    {
        invocation.SelectedTenant = previousSelected;
        return failure;
    }

    private async ValueTask<ProjectResolveOutcome> ResolveProjectAsync(string projectId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(projectId)
            || !Identifiers.IsValidDocumentId(projectId)
            || PlatformIdentity.IsPlatformProject(projectId))
        {
            return HostFailure.Forbidden("Access to this project is not allowed.");
        }

        return await systemStore.GetProjectAsync(projectId, cancellationToken).ConfigureAwait(false) switch
        {
            ProjectInfo project when string.Equals(project.Id, projectId, StringComparison.Ordinal) && !project.IsPlatform => project,
            ProjectInfo => HostFailure.Forbidden("Access to this project is not allowed."),
            SystemNotFound => HostFailure.Missing("The project was not found."),
            SystemStorageError => HostFailure.Unavailable("The database catalog is temporarily unavailable."),
        };
    }

    private async ValueTask<AppDataTargetResult> ResolveOrdinaryBindingAsync(
        ProjectInfo project,
        string bindingName,
        AppDatabaseBinding binding,
        CancellationToken cancellationToken)
    {
        var dbName = binding.Name;
        if (string.IsNullOrEmpty(dbName) || !Identifiers.IsValidName(dbName))
        {
            return HostFailure.Forbidden("The bound database name is invalid.");
        }

        if (PlatformIdentity.IsProtectedDatabase(project.Id, dbName)
            || PlatformIdentity.IsReservedDatabaseName(project.Id, dbName)
            || dbName.StartsWith(TenantIdentity.DatabasePrefix, StringComparison.Ordinal)
            || TenantAccess.IsTenantHandle(dbName))
        {
            return HostFailure.Forbidden("Access to this database is not allowed.");
        }

        var found = await catchUp.FindDatabaseAsync(project.Id, dbName, cancellationToken).ConfigureAwait(false);
        return found switch
        {
            DatabaseInfo db => VerifyOrdinaryDatabase(project, bindingName, dbName, binding.Access, db),
            SystemNotFound => HostFailure.Missing("The bound database was not found."),
            SystemStorageError or PeersUndecided => HostFailure.Unavailable("The database catalog is temporarily unavailable."),
        };
    }

    private AppDataTargetResult VerifyOrdinaryDatabase(
        ProjectInfo project,
        string bindingName,
        string expectedName,
        AppAccess access,
        DatabaseInfo db)
    {
        if (!string.Equals(db.ProjectId, project.Id, StringComparison.Ordinal)
            || !string.Equals(db.Name, expectedName, StringComparison.Ordinal)
            || db.IsPlatform
            || PlatformIdentity.IsProtectedDatabase(project.Id, db.Name)
            || PlatformIdentity.IsProtectedDatabaseId(db.Id)
            || db.Tenant is not null
            || db.Name.StartsWith(TenantIdentity.DatabasePrefix, StringComparison.Ordinal)
            || TenantAccess.IsTenantHandle(db.Name)
            || TenantAccess.Verify(project.Id, db) is not OrdinaryDatabaseBinding)
        {
            return HostFailure.Forbidden("Access to this database is not allowed.");
        }

        if (!DatabaseRegions.AllowsRegion(db.Regions, config.Region))
        {
            return HostFailure.WrongRegion("The bound database is not hosted in this region.");
        }

        var engineKey = SystemStore.ResolveEngineKey(project.Id, db.Name);
        return new AppDataTarget(bindingName, db, engineKey, access, project.OwnerId);
    }

    private ValueTask<AppDataTargetResult> ResolveTenantBindingAsync(
        AppInvocation invocation,
        ProjectInfo project,
        string bindingName,
        AppDatabaseBinding binding,
        CancellationToken cancellationToken)
    {
        string tenantId;
        if (invocation.Tenant is { } pinned)
        {
            if (invocation.SelectedTenant is { Length: > 0 } selected
                && !string.Equals(selected, pinned.Id, StringComparison.Ordinal))
            {
                return ValueTask.FromResult<AppDataTargetResult>(
                    HostFailure.Forbidden("The selected tenant does not match the invocation tenant."));
            }

            tenantId = pinned.Id;
        }
        else if (invocation.SelectedTenant is { Length: > 0 } selected)
        {
            tenantId = selected;
        }
        else
        {
            return ValueTask.FromResult<AppDataTargetResult>(
                HostFailure.Forbidden("No tenant is active for this invocation."));
        }

        return ResolveTenantDatabaseAsync(project, tenantId, bindingName, binding, cancellationToken);
    }

    private async ValueTask<AppDataTargetResult> ResolveTenantDatabaseAsync(
        ProjectInfo project,
        string tenantId,
        string bindingName,
        AppDatabaseBinding binding,
        CancellationToken cancellationToken)
    {
        var defaultSpec = new TenantDatabaseSpec(DefaultTenantDatabaseName, TenancyRules.DefaultEnvironment, TenancyRules.DefaultService);
        var defaultHandle = TenantIdentity.DatabaseName(TenantIdentity.DatabaseId(project.Id, tenantId, defaultSpec));
        var direct = await catchUp.FindDatabaseAsync(project.Id, defaultHandle, cancellationToken).ConfigureAwait(false);
        switch (direct)
        {
            case DatabaseInfo db:
                return VerifyTenantDatabase(project, tenantId, bindingName, binding.Access, db);
            case SystemStorageError or PeersUndecided:
                return HostFailure.Unavailable("The database catalog is temporarily unavailable.");
            case SystemNotFound:
                break;
        }

        var directory = await systemStore.QueryDatabaseDirectoryAsync(
            project.Id,
            new DatabaseDirectorySpec(new TenantDirectoryMode(tenantId, null, null), null, 10, null, IncludeSystem: false),
            cancellationToken).ConfigureAwait(false);

        return directory switch
        {
            DatabaseDirectorySlice slice => PickTenantDatabase(project, tenantId, bindingName, binding.Access, slice.Items),
            SystemValidation => HostFailure.Invalid("The tenant database could not be resolved."),
            SystemStorageError => HostFailure.Unavailable("The database catalog is temporarily unavailable."),
        };
    }

    private AppDataTargetResult PickTenantDatabase(
        ProjectInfo project,
        string tenantId,
        string bindingName,
        AppAccess access,
        IReadOnlyList<DatabaseInfo> items)
    {
        if (items.Count == 0)
        {
            return HostFailure.Missing("No database was found for this tenant.");
        }

        DatabaseInfo? chosen = null;
        if (items.Count == 1)
        {
            chosen = items[0];
        }
        else
        {
            for (var i = 0; i < items.Count; i++)
            {
                if (items[i].Tenant is { Name: DefaultTenantDatabaseName } b
                    && string.Equals(b.TenantId, tenantId, StringComparison.Ordinal))
                {
                    if (chosen is not null)
                    {
                        return HostFailure.Conflict("The tenant has multiple main databases.");
                    }

                    chosen = items[i];
                }
            }
        }

        return chosen is not null
            ? VerifyTenantDatabase(project, tenantId, bindingName, access, chosen)
            : HostFailure.Missing("No default database was found for this tenant.");
    }

    private AppDataTargetResult VerifyTenantDatabase(
        ProjectInfo project,
        string tenantId,
        string bindingName,
        AppAccess access,
        DatabaseInfo db)
    {
        if (!string.Equals(db.ProjectId, project.Id, StringComparison.Ordinal)
            || db.IsPlatform
            || PlatformIdentity.IsProtectedDatabase(project.Id, db.Name)
            || PlatformIdentity.IsProtectedDatabaseId(db.Id))
        {
            return HostFailure.Forbidden("Access to this database is not allowed.");
        }

        var verified = TenantAccess.Verify(project.Id, db);
        if (verified is not VerifiedTenantBinding bound
            || !string.Equals(bound.Binding.TenantId, tenantId, StringComparison.Ordinal))
        {
            return HostFailure.Forbidden("The database does not belong to the active tenant.");
        }

        if (!DatabaseRegions.AllowsRegion(db.Regions, config.Region))
        {
            return HostFailure.WrongRegion("The tenant database is not hosted in this region.");
        }

        var engineKey = SystemStore.ResolveEngineKey(project.Id, db.Name);
        return new AppDataTarget(bindingName, db, engineKey, access, project.OwnerId, bound.Binding);
    }
}
