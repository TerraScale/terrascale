using TerraScale.Engine;
using TerraScale.Hosting;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Hosting.Identity;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Features.Tenancy;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Data;

public sealed record AppRowScope(string TenantField, string TenantId);

public sealed record AppDataTarget(
    string BindingName,
    DatabaseInfo Database,
    string EngineKey,
    AppAccess Access,
    string OwnerId,
    TenantDatabaseBinding? Tenant = null)
{
    public AppDataScope Scope { get; init; }

    public AppRowScope? RowScope { get; init; }
}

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
    ServerConfig config,
    FeatureGateStore? features = null)
{
    public const string DefaultBinding = "main";
    public const string DefaultTenantBinding = "tenant";
    private const string DefaultTenantDatabaseName = "main";
    private const int MaxTenantIdLength = 128;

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

        if (await CheckTenancyGateAsync(invocation, cancellationToken).ConfigureAwait(false) is { } gateFailure)
        {
            return gateFailure;
        }

        if (CheckBindingScope(invocation, binding, write) is { } scopeFailure)
        {
            return scopeFailure;
        }

        if (write && binding.Access != AppAccess.Write)
        {
            return HostFailure.Forbidden("This database binding is read-only.");
        }

        return await ResolveProjectAsync(invocation.Key.ProjectId, cancellationToken).ConfigureAwait(false) switch
        {
            HostFailure failure => failure,
            ProjectInfo project when binding.Tenant => await ResolveTenantBindingAsync(invocation, project, name, binding, cancellationToken).ConfigureAwait(false),
            ProjectInfo project => await ResolveOrdinaryBindingAsync(invocation, project, name, binding, cancellationToken).ConfigureAwait(false),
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

        if (invocation.Manifest.Tenancy is { Required: true })
        {
            return HostFailure.Forbidden("The tenant operation is forbidden when tenancy is required.");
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

        if (binding.Scope == AppDataScope.Shared)
        {
            return HostFailure.Forbidden("A tenant database binding cannot use shared scope.");
        }

        return await ResolveProjectAsync(invocation.Key.ProjectId, cancellationToken).ConfigureAwait(false) switch
        {
            HostFailure failure => failure,
            ProjectInfo project => await SelectAndResolveTenantDatabaseAsync(invocation, project, name, binding, externalId, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<HostFailure?> CheckTenancyGateAsync(AppInvocation invocation, CancellationToken cancellationToken)
    {
        if (invocation.Manifest.Tenancy is not { Required: true } tenancy)
        {
            return null;
        }

        if (invocation.Tenant is not { } tenant || !IsValidTenantId(tenant.Id))
        {
            return HostFailure.Forbidden("An active tenant is required for this app.");
        }

        if (invocation.SelectedTenant is { Length: > 0 } selected
            && !string.Equals(selected, tenant.Id, StringComparison.Ordinal))
        {
            return HostFailure.Forbidden("The selected tenant does not match the invocation tenant.");
        }

        if (string.IsNullOrWhiteSpace(tenancy.Feature))
        {
            return null;
        }

        if (features is null)
        {
            return HostFailure.Forbidden("Tenant feature verification is unavailable.");
        }

        return await features.EvaluateAsync(invocation.Key.ProjectId, tenancy.Feature, tenant.Id, cancellationToken).ConfigureAwait(false) switch
        {
            FeatureDecision { Enabled: true } => null,
            FeatureDecision => HostFailure.Forbidden("The active tenant does not have the required feature."),
            SystemStorageError => HostFailure.Unavailable("Tenant feature status is temporarily unavailable."),
        };
    }

    private static HostFailure? CheckBindingScope(AppInvocation invocation, AppDatabaseBinding binding, bool write)
    {
        var required = invocation.Manifest.Tenancy is { Required: true };
        if (required && binding.Scope == AppDataScope.Unscoped)
        {
            return HostFailure.Forbidden("Database binding must declare a tenancy scope when tenancy is required.");
        }

        if (binding.Scope == AppDataScope.Shared)
        {
            if (binding.Tenant)
            {
                return HostFailure.Forbidden("A tenant database binding cannot use shared scope.");
            }

            if (write || binding.Access != AppAccess.Read)
            {
                return HostFailure.Forbidden("Shared database bindings are read-only.");
            }
        }

        if (required && binding.Tenant && binding.Scope != AppDataScope.Tenant)
        {
            return HostFailure.Forbidden("Tenant database bindings require tenant scope.");
        }

        return null;
    }

    private static bool TryResolveRowScope(AppInvocation invocation, AppDatabaseBinding binding, out AppRowScope? scope, out HostFailure? error)
    {
        scope = null;
        error = null;
        if (binding.Scope != AppDataScope.Tenant || binding.Tenant)
        {
            return true;
        }

        if (!TryResolveActiveTenantId(invocation, out var tenantId, out error))
        {
            return false;
        }

        var tenantField = binding.TenantField;
        if (!Identifiers.IsValidName(tenantField) || AppRowScoping.IsReservedTenantField(tenantField))
        {
            error = HostFailure.Forbidden("The database binding declares an invalid tenant field.");
            return false;
        }

        scope = new AppRowScope(tenantField, tenantId);
        return true;
    }

    private static bool TryResolveActiveTenantId(AppInvocation invocation, out string tenantId, out HostFailure? error)
    {
        var required = invocation.Manifest.Tenancy is { Required: true };
        if (invocation.Tenant is { } pinned)
        {
            if (!IsValidTenantId(pinned.Id))
            {
                tenantId = string.Empty;
                error = HostFailure.Forbidden("The active tenant identifier is invalid.");
                return false;
            }

            if (invocation.SelectedTenant is { Length: > 0 } selected
                && !string.Equals(selected, pinned.Id, StringComparison.Ordinal))
            {
                tenantId = string.Empty;
                error = HostFailure.Forbidden("The selected tenant does not match the invocation tenant.");
                return false;
            }

            tenantId = pinned.Id;
            error = null;
            return true;
        }

        if (!required && invocation.SelectedTenant is { Length: > 0 } chosen && IsValidTenantId(chosen))
        {
            tenantId = chosen;
            error = null;
            return true;
        }

        tenantId = string.Empty;
        error = HostFailure.Forbidden("No tenant is active for this invocation.");
        return false;
    }

    private static bool IsValidTenantId(string? tenantId)
    {
        if (tenantId is not { Length: >= 1 and <= MaxTenantIdLength })
        {
            return false;
        }

        for (var i = 0; i < tenantId.Length; i++)
        {
            if (char.IsControl(tenantId[i]))
            {
                return false;
            }
        }

        return true;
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
        AppInvocation invocation,
        ProjectInfo project,
        string bindingName,
        AppDatabaseBinding binding,
        CancellationToken cancellationToken)
    {
        if (!TryResolveRowScope(invocation, binding, out var rowScope, out var scopeError))
        {
            return scopeError!;
        }

        var dbName = binding.Name;
        if (string.IsNullOrEmpty(dbName) || !Identifiers.IsValidName(dbName))
        {
            return HostFailure.Forbidden("The bound database name is invalid.");
        }

        if (PlatformIdentity.IsHiddenDatabase(project.Id, dbName)
            || PlatformIdentity.IsReservedDatabaseName(project.Id, dbName)
            || dbName.StartsWith(TenantIdentity.DatabasePrefix, StringComparison.Ordinal)
            || TenantAccess.IsTenantHandle(dbName))
        {
            return HostFailure.Forbidden("Access to this database is not allowed.");
        }

        var found = await catchUp.FindDatabaseAsync(project.Id, dbName, cancellationToken).ConfigureAwait(false);
        return found switch
        {
            DatabaseInfo db => VerifyOrdinaryDatabase(project, bindingName, dbName, binding.Access, binding.Scope, rowScope, db),
            SystemNotFound => HostFailure.Missing("The bound database was not found."),
            SystemStorageError or PeersUndecided => HostFailure.Unavailable("The database catalog is temporarily unavailable."),
        };
    }

    private AppDataTargetResult VerifyOrdinaryDatabase(
        ProjectInfo project,
        string bindingName,
        string expectedName,
        AppAccess access,
        AppDataScope scope,
        AppRowScope? rowScope,
        DatabaseInfo db)
    {
        if (!string.Equals(db.ProjectId, project.Id, StringComparison.Ordinal)
            || !string.Equals(db.Name, expectedName, StringComparison.Ordinal)
            || db.IsPlatform
            || PlatformIdentity.IsHiddenDatabase(project.Id, db.Name)
            || PlatformIdentity.IsProtectedDatabaseId(db.Id)
            || db.Tenant is not null
            || db.Name.StartsWith(TenantIdentity.DatabasePrefix, StringComparison.Ordinal)
            || TenantAccess.IsTenantHandle(db.Name)
            || TenantAccess.Verify(project.Id, db) is not OrdinaryDatabaseBinding)
        {
            return HostFailure.Forbidden("Access to this database is not allowed.");
        }

        if (!DatabaseReadiness.IsReady(db))
        {
            return new HostFailure(DatabaseReadiness.Code, DatabaseReadiness.Message, true);
        }
        if (db.IsStrong)
        {
            return HostFailure.Forbidden("Hosted apps cannot use a strongly or regionally consistent database yet.");
        }

        if (!DatabaseRegions.AllowsRegion(db.Regions, config.Region))
        {
            return HostFailure.WrongRegion("The bound database is not hosted in this region.");
        }

        var engineKey = SystemStore.ResolveEngineKey(project.Id, db.Name);
        return new AppDataTarget(bindingName, db, engineKey, access, project.OwnerId)
        {
            Scope = scope,
            RowScope = rowScope,
        };
    }

    private ValueTask<AppDataTargetResult> ResolveTenantBindingAsync(
        AppInvocation invocation,
        ProjectInfo project,
        string bindingName,
        AppDatabaseBinding binding,
        CancellationToken cancellationToken)
    {
        if (!TryResolveActiveTenantId(invocation, out var tenantId, out var error))
        {
            return ValueTask.FromResult<AppDataTargetResult>(error!);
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
        switch (await systemStore.GetDatabaseByNameAsync(project.Id, defaultHandle, cancellationToken).ConfigureAwait(false))
        {
            case DatabaseInfo db:
                return VerifyTenantDatabase(project, tenantId, bindingName, binding.Access, binding.Scope, db);
            case SystemStorageError:
                return HostFailure.Unavailable("The database catalog is temporarily unavailable.");
            case SystemNotFound:
                break;
        }

        var listed = await FindListedTenantDatabaseAsync(project, tenantId, bindingName, binding, cancellationToken).ConfigureAwait(false);
        if (listed is not HostFailure { Code: "not_found" })
        {
            return listed;
        }

        return await catchUp.FindDatabaseAsync(project.Id, defaultHandle, cancellationToken).ConfigureAwait(false) switch
        {
            DatabaseInfo db => VerifyTenantDatabase(project, tenantId, bindingName, binding.Access, binding.Scope, db),
            SystemStorageError or PeersUndecided => HostFailure.Unavailable("The database catalog is temporarily unavailable."),
            SystemNotFound => await FindListedTenantDatabaseAsync(project, tenantId, bindingName, binding, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<AppDataTargetResult> FindListedTenantDatabaseAsync(
        ProjectInfo project,
        string tenantId,
        string bindingName,
        AppDatabaseBinding binding,
        CancellationToken cancellationToken)
    {
        var directory = await systemStore.QueryDatabaseDirectoryAsync(
            project.Id,
            new DatabaseDirectorySpec(new TenantDirectoryMode(tenantId, null, null), null, 10, null, IncludeSystem: false),
            cancellationToken).ConfigureAwait(false);

        return directory switch
        {
            DatabaseDirectorySlice slice => PickTenantDatabase(project, tenantId, bindingName, binding.Access, binding.Scope, slice.Items),
            SystemValidation => HostFailure.Invalid("The tenant database could not be resolved."),
            SystemStorageError => HostFailure.Unavailable("The database catalog is temporarily unavailable."),
        };
    }

    private AppDataTargetResult PickTenantDatabase(
        ProjectInfo project,
        string tenantId,
        string bindingName,
        AppAccess access,
        AppDataScope scope,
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
            ? VerifyTenantDatabase(project, tenantId, bindingName, access, scope, chosen)
            : HostFailure.Missing("No default database was found for this tenant.");
    }

    private AppDataTargetResult VerifyTenantDatabase(
        ProjectInfo project,
        string tenantId,
        string bindingName,
        AppAccess access,
        AppDataScope scope,
        DatabaseInfo db)
    {
        if (!string.Equals(db.ProjectId, project.Id, StringComparison.Ordinal)
            || db.IsPlatform
            || PlatformIdentity.IsHiddenDatabase(project.Id, db.Name)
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

        if (db.IsStrong)
        {
            return HostFailure.Forbidden("Hosted apps cannot use a strongly or regionally consistent database yet.");
        }

        if (!DatabaseRegions.AllowsRegion(db.Regions, config.Region))
        {
            return HostFailure.WrongRegion("The tenant database is not hosted in this region.");
        }

        var engineKey = SystemStore.ResolveEngineKey(project.Id, db.Name);
        return new AppDataTarget(bindingName, db, engineKey, access, project.OwnerId, bound.Binding)
        {
            Scope = scope,
        };
    }
}
