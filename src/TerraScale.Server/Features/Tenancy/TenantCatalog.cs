using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Consistency;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Tenancy;

public readonly record struct TenancyNotEnabled(string Message);

public readonly record struct TenancyFeatureDisabled;

public sealed record TenantProvisioned(TenantInfo Tenant, IReadOnlyList<DatabaseInfo> Databases);

public readonly union TenancyUpdateOutcome(TenancySettings, SystemValidation, SystemConflict, SystemStorageError);

public readonly union TenantListOutcome(TenantListResponse, SystemValidation, SystemStorageError);

public readonly union TenantEnsureOutcome(
    TenantProvisioned,
    TenancyNotEnabled,
    SystemValidation,
    SystemConflict,
    TenancyFeatureDisabled,
    PlanLimitExceeded,
    SystemStorageError);

public readonly union TenantDatabaseOutcome(
    DatabaseInfo,
    SystemValidation,
    SystemNotFound,
    SystemConflict,
    TenancyFeatureDisabled,
    PlanLimitExceeded,
    SystemStorageError);

public sealed partial class TenantCatalog(
    FileCatalogStore files,
    SystemStore systemStore,
    BillingStore billingStore,
    FeatureGateStore features,
    ServerConfig config,
    PeerDiscovery discovery,
    TenantAuthority authority,
    TenantAuthorityClient authorityClient,
    StrongAuthority strong,
    TenantAudit audit) : IServerInitializer
{
    private const string RegionsResource = "regions_per_database";

    internal static readonly SystemConflict RequiredTenantDeleted = new("The tenant this API key reaches was deleted. The key cannot create a new one.");

    private sealed record Reserved(TenantInfo? Tenant, IReadOnlyList<DatabaseInfo> Databases);

    private sealed record RegionPlan(IReadOnlyList<string> Regions);

    private readonly union ReserveOutcome(
        Reserved,
        SystemValidation,
        SystemConflict,
        SystemNotFound,
        TenancyFeatureDisabled,
        PlanLimitExceeded,
        SystemStorageError);

    private readonly union SpecVerification(bool, SystemValidation, SystemStorageError);

    private readonly union RegionPlanOutcome(RegionPlan, SystemValidation, PlanLimitExceeded);

    private readonly union QuotaGrant(string, TenancyFeatureDisabled, PlanLimitExceeded, SystemStorageError);

    int IServerInitializer.Order => 1;

    ValueTask<StartupOutcome> IServerInitializer.InitializeServerAsync(CancellationToken cancellationToken) =>
        systemStore.EnsureTenancySchemaAsync(cancellationToken);

    public ValueTask<TenancySettingsReadOutcome> GetSettingsAsync(string projectId, CancellationToken cancellationToken) =>
        systemStore.GetTenancySettingsAsync(projectId, cancellationToken);

    public async ValueTask<TenancyUpdateOutcome> UpdateSettingsAsync(ProjectInfo project, TenancySettings settings, CancellationToken cancellationToken) =>
        TenantAuthorityReplies.ToPublic(await UpdateSettingsAsync(project, settings, TenantAuditActor.System, cancellationToken));

    public async ValueTask<TenancyUpdateRoutedOutcome> UpdateSettingsAsync(
        ProjectInfo project,
        TenancySettings settings,
        TenantAuditActor actor,
        CancellationToken cancellationToken)
    {
        var normalized = TenancyRules.NormalizeSettings(settings);
        return normalized switch
        {
            SystemValidation invalid => invalid,
            TenancySettings valid => authority.Resolve() switch
            {
                TenantAuthorityLocal => await ApplySettingsAsync(project, valid, actor, cancellationToken),
                TenantAuthorityRemote remote => await authorityClient.SendAsync(
                        remote.Peer,
                        Command(valid.Types.Any(static type => type.Databases?.Any(static spec => spec.IsRegional) == true) ? TenantAuthorityKinds.ConsistentSettings : TenantAuthorityKinds.Settings, project, remote.Peer.Node, actor) with { Settings = valid },
                        cancellationToken) switch
                    {
                        TenantAuthorityReply reply => TenantAuthorityReplies.ToUpdate(reply),
                        TenancyAuthorityUnavailable unavailable => unavailable,
                    },
                TenancyAuthorityUnavailable unavailable => unavailable,
            },
        };
    }

    public ValueTask<TenantLookupOutcome> GetTenantAsync(string projectId, string tenantId, CancellationToken cancellationToken) =>
        systemStore.GetTenantAsync(projectId, tenantId, includeDatabaseCount: true, cancellationToken);

    internal async ValueTask<TenantIdOutcome> TenantIdForAsync(string projectId, EnsureTenantRequest request, CancellationToken cancellationToken) =>
        await systemStore.FindTenantAsync(projectId, request.Type, request.ExternalId, cancellationToken) switch
        {
            TenantInfo tenant => tenant.Id,
            SystemNotFound => await systemStore.NewTenantIdAsync(projectId, request.Type, request.ExternalId, cancellationToken),
            SystemStorageError error => error,
        };

    public ValueTask<TenantListOutcome> ListTenantsAsync(string projectId, TenantDirectoryQuery query, CancellationToken cancellationToken) =>
        ListTenantsAsync(projectId, query, platformOwnerUserId: null, cancellationToken);

    public async ValueTask<TenantListOutcome> ListTenantsAsync(
        string projectId,
        TenantDirectoryQuery query,
        string? platformOwnerUserId,
        CancellationToken cancellationToken)
    {
        var normalized = TenancyRules.NormalizeDirectory(query);
        return normalized switch
        {
            SystemValidation invalid => invalid,
            TenantDirectoryRequest request => await ListPageAsync(projectId, request, platformOwnerUserId, cancellationToken),
        };
    }

    public async ValueTask<TenantEnsureOutcome> EnsureTenantAsync(ProjectInfo project, EnsureTenantRequest request, CancellationToken cancellationToken) =>
        TenantAuthorityReplies.ToPublic(await EnsureTenantAsync(project, request, requiredTenantId: null, TenantAuditActor.System, cancellationToken));

    public async ValueTask<TenantEnsureRoutedOutcome> EnsureTenantAsync(
        ProjectInfo project,
        EnsureTenantRequest request,
        string? requiredTenantId,
        TenantAuditActor actor,
        CancellationToken cancellationToken)
    {
        var settings = await systemStore.GetTenancySettingsAsync(project.Id, cancellationToken);
        return settings switch
        {
            TenancySettings { Types.Count: 0 } => new TenancyNotEnabled("Tenancy is not enabled for this project."),
            TenancySettings => await RouteEnsureAsync(project, TenantAuthorityKinds.Tenant, request, requiredTenantId, actor, cancellationToken),
            SystemStorageError error => error,
        };
    }

    public async ValueTask<TenantEnsureOutcome> EnsurePersonalTenantAsync(
        ProjectInfo project,
        string appId,
        string userId,
        string displayName,
        IReadOnlyDictionary<string, string>? attributes,
        CancellationToken cancellationToken)
    {
        var settings = await systemStore.GetTenancySettingsAsync(project.Id, cancellationToken);
        var request = new EnsureTenantRequest(TenancyRules.PersonType, TenantIdentity.PersonalExternalId(appId, userId), displayName, attributes);
        return settings switch
        {
            TenancySettings { PersonalDatabases: false } => new TenancyNotEnabled("Personal databases are not enabled for this project."),
            TenancySettings => TenantAuthorityReplies.ToPublic(
                await RouteEnsureAsync(project, TenantAuthorityKinds.Personal, request, requiredTenantId: null, TenantAuditActor.System, cancellationToken)),
            SystemStorageError error => error,
        };
    }

    public async ValueTask<TenantDatabaseOutcome> CreateTenantDatabaseAsync(
        ProjectInfo project,
        string tenantId,
        TenantDatabaseSpec spec,
        CancellationToken cancellationToken) =>
        TenantAuthorityReplies.ToPublic(await CreateTenantDatabaseAsync(project, tenantId, spec, TenantAuditActor.System, cancellationToken));

    public async ValueTask<TenantDatabaseRoutedOutcome> CreateTenantDatabaseAsync(
        ProjectInfo project,
        string tenantId,
        TenantDatabaseSpec spec,
        TenantAuditActor actor,
        CancellationToken cancellationToken)
    {
        var normalized = TenancyRules.NormalizeSpec(spec);
        return normalized switch
        {
            SystemValidation invalid => invalid,
            TenantDatabaseSpec valid => authority.Resolve() switch
            {
                TenantAuthorityLocal => await ApplyTenantDatabaseAsync(project, tenantId, valid, actor, config.Region, cancellationToken),
                TenantAuthorityRemote remote => await authorityClient.SendAsync(
                        remote.Peer,
                        Command(valid.IsRegional ? TenantAuthorityKinds.ConsistentTenantDatabase : TenantAuthorityKinds.TenantDatabase, project, remote.Peer.Node, actor) with { TenantId = tenantId, Database = valid },
                        cancellationToken) switch
                    {
                        TenantAuthorityReply reply => TenantAuthorityReplies.ToTenantDatabase(reply),
                        TenancyAuthorityUnavailable unavailable => unavailable,
                    },
                TenancyAuthorityUnavailable unavailable => unavailable,
            },
        };
    }

    internal async ValueTask<TenancyUpdateRoutedOutcome> ApplySettingsAsync(
        ProjectInfo project,
        TenancySettings settings,
        TenantAuditActor actor,
        CancellationToken cancellationToken)
    {
        var normalized = TenancyRules.NormalizeSettings(settings);
        return normalized switch
        {
            SystemValidation invalid => invalid,
            TenancySettings valid => await systemStore.GetTenancySettingsAsync(project.Id, cancellationToken) switch
            {
                TenancySettings previous => await VerifyAndSaveAsync(project, valid, previous, actor, cancellationToken),
                SystemStorageError error => error,
            },
        };
    }

    internal async ValueTask<TenantEnsureRoutedOutcome> ApplyEnsureAsync(
        ProjectInfo project,
        string kind,
        EnsureTenantRequest request,
        string? requiredTenantId,
        TenantAuditActor actor,
        string preferredRegion,
        CancellationToken cancellationToken)
    {
        var personal = string.Equals(kind, TenantAuthorityKinds.Personal, StringComparison.Ordinal);
        var settings = await systemStore.GetTenancySettingsAsync(project.Id, cancellationToken);
        return settings switch
        {
            TenancySettings { PersonalDatabases: false } when personal =>
                new TenancyNotEnabled("Personal databases are not enabled for this project."),
            TenancySettings { Types.Count: 0 } => new TenancyNotEnabled("Tenancy is not enabled for this project."),
            TenancySettings configured => await EnsureConfiguredAsync(project, configured, request, requiredTenantId, renames: !personal, actor, preferredRegion, cancellationToken),
            SystemStorageError error => error,
        };
    }

    internal async ValueTask<TenantDatabaseRoutedOutcome> ApplyTenantDatabaseAsync(
        ProjectInfo project,
        string tenantId,
        TenantDatabaseSpec spec,
        TenantAuditActor actor,
        string preferredRegion,
        CancellationToken cancellationToken)
    {
        var normalized = TenancyRules.NormalizeSpec(spec);
        return normalized switch
        {
            SystemValidation invalid => invalid,
            TenantDatabaseSpec valid => await systemStore.GetTenantAsync(project.Id, tenantId, cancellationToken) switch
            {
                TenantInfo tenant => await ProvisionDatabaseAsync(project, tenant, valid, actor, preferredRegion, cancellationToken),
                SystemNotFound notFound => notFound,
                SystemStorageError error => error,
            },
        };
    }

    private async ValueTask<TenantEnsureRoutedOutcome> RouteEnsureAsync(
        ProjectInfo project,
        string kind,
        EnsureTenantRequest request,
        string? requiredTenantId,
        TenantAuditActor actor,
        CancellationToken cancellationToken) =>
        authority.Resolve() switch
        {
            TenantAuthorityLocal => await ApplyEnsureAsync(project, kind, request, requiredTenantId, actor, config.Region, cancellationToken),
            TenantAuthorityRemote remote => await authorityClient.SendAsync(
                    remote.Peer,
                    Command(kind, project, remote.Peer.Node, actor) with { Tenant = request, TenantId = requiredTenantId },
                    cancellationToken) switch
                {
                    TenantAuthorityReply reply => TenantAuthorityReplies.ToEnsure(reply),
                    TenancyAuthorityUnavailable unavailable => unavailable,
                },
            TenancyAuthorityUnavailable unavailable => unavailable,
        };

    private TenantAuthorityCommand Command(string kind, ProjectInfo project, string authorityNode, TenantAuditActor actor) =>
        new(kind, project.Id, authorityNode, config.Region, actor) { KnowsLaterTenantIds = true };

    private async ValueTask<TenantDatabaseRoutedOutcome> ProvisionDatabaseAsync(
        ProjectInfo project,
        TenantInfo tenant,
        TenantDatabaseSpec spec,
        TenantAuditActor actor,
        string preferredRegion,
        CancellationToken cancellationToken)
    {
        var reserved = await ReserveAsync(project, tenant.Id, tenant.Type, null, requiredTenantId: null, renames: false, [spec], actor, preferredRegion, cancellationToken);
        return reserved switch
        {
            Reserved { Databases: [var database] } when spec.Consistency is { } wanted && !string.Equals(wanted, database.Consistency, StringComparison.Ordinal) => new SystemConflict(
                $"Tenant database '{spec.Environment}/{spec.Service}/{spec.Name}' already exists as '{database.Name}' with consistency '{database.Consistency}'. Change the consistency of that database with PATCH /databases/{database.Name}."),
            Reserved { Databases: [var database] } when MatchesPin(database, spec) => database,
            Reserved { Databases: [var database] } => new SystemConflict(
                $"Tenant database '{spec.Environment}/{spec.Service}/{spec.Name}' already exists as '{database.Name}' with a different template pin."),
            Reserved => new SystemStorageError("Tenant database reservation returned an unexpected result."),
            SystemValidation invalid => invalid,
            SystemConflict conflict => conflict,
            SystemNotFound notFound => notFound,
            TenancyFeatureDisabled disabled => disabled,
            PlanLimitExceeded exceeded => exceeded,
            SystemStorageError error => error,
        };
    }

    private async ValueTask<TenantEnsureRoutedOutcome> EnsureConfiguredAsync(
        ProjectInfo project,
        TenancySettings settings,
        EnsureTenantRequest request,
        string? requiredTenantId,
        bool renames,
        TenantAuditActor actor,
        string preferredRegion,
        CancellationToken cancellationToken)
    {
        var normalized = TenancyRules.NormalizeTenant(project.Id, settings, request);
        return normalized switch
        {
            SystemValidation invalid => invalid,
            NormalizedTenant tenant => await ProvisionTenantAsync(project, tenant, requiredTenantId, renames, actor, preferredRegion, cancellationToken),
        };
    }

    private async ValueTask<TenantEnsureRoutedOutcome> ProvisionTenantAsync(
        ProjectInfo project,
        NormalizedTenant tenant,
        string? requiredTenantId,
        bool renames,
        TenantAuditActor actor,
        string preferredRegion,
        CancellationToken cancellationToken)
    {
        var reserved = await ReserveAsync(
            project,
            tenant.Record.Id,
            tenant.Type.Key,
            tenant.Record,
            requiredTenantId,
            renames,
            tenant.Type.Databases ?? [],
            actor,
            preferredRegion,
            cancellationToken);
        return reserved switch
        {
            Reserved { Tenant: { } info } done => new TenantProvisioned(info, done.Databases),
            Reserved => new SystemStorageError("Tenant reservation returned no tenant."),
            SystemValidation invalid => invalid,
            SystemConflict conflict => conflict,
            SystemNotFound notFound => new SystemStorageError(notFound.Message),
            TenancyFeatureDisabled disabled => disabled,
            PlanLimitExceeded exceeded => exceeded,
            SystemStorageError error => error,
        };
    }

    private async ValueTask<ReserveOutcome> ReserveAsync(
        ProjectInfo project,
        string tenantId,
        string tenantType,
        TenantRecord? candidate,
        string? requiredTenantId,
        bool renames,
        IReadOnlyList<TenantDatabaseSpec> specs,
        TenantAuditActor actor,
        string preferredRegion,
        CancellationToken cancellationToken)
    {
        using var quotaGate = await billingStore.AcquireOwnerQuotaGateAsync(project.OwnerId, cancellationToken);
        using var projectGate = await systemStore.AcquireProjectDatabasesGateAsync(project.Id, cancellationToken);

        TenantInfo? existingTenant = null;
        if (candidate is { } wanted)
        {
            var lookup = await systemStore.FindTenantAsync(project.Id, wanted.Type, wanted.ExternalId, cancellationToken);
            switch (lookup)
            {
                case TenantInfo found:
                    existingTenant = found;
                    tenantId = found.Id;
                    break;
                case SystemNotFound:
                    switch (await systemStore.NewTenantIdAsync(project.Id, wanted.Type, wanted.ExternalId, cancellationToken))
                    {
                        case string unused:
                            tenantId = unused;
                            candidate = wanted with { Id = unused };
                            break;
                        case SystemStorageError error:
                            return error;
                    }

                    break;
                case SystemStorageError error:
                    return error;
            }

            if (requiredTenantId is { } required && !string.Equals(required, tenantId, StringComparison.Ordinal))
            {
                return RequiredTenantDeleted;
            }
        }
        else
        {
            switch (await systemStore.GetTenantAsync(project.Id, tenantId, cancellationToken))
            {
                case TenantInfo:
                    break;
                case SystemNotFound notFound:
                    return notFound;
                case SystemStorageError error:
                    return error;
            }
        }

        if (existingTenant is null && candidate is { DisplayName.Length: 0 })
        {
            return TenancyRules.InvalidDisplayName;
        }

        var rename = renames
            && existingTenant is { } stored
            && candidate is { DisplayName: { Length: > 0 } name }
            && !string.Equals(stored.DisplayName, name, StringComparison.Ordinal)
                ? new TenantRename(stored.Id, stored.DisplayName, name)
                : null;

        var existing = new DatabaseInfo?[specs.Count];
        List<int> missing = [];
        for (var i = 0; i < specs.Count; i++)
        {
            var lookup = await systemStore.GetDatabaseByIdAsync(project.Id, TenantIdentity.DatabaseId(project.Id, tenantId, specs[i]), cancellationToken);
            switch (lookup)
            {
                case DatabaseInfo found:
                    existing[i] = found;
                    break;
                case SystemNotFound:
                    missing.Add(i);
                    break;
                case SystemStorageError error:
                    return error;
            }
        }

        var tenantToCreate = existingTenant is null ? candidate : null;
        List<TenantDatabaseReservation> reservations = [];
        if (missing.Count > 0)
        {
            foreach (var index in missing)
            {
                var verified = await VerifySpecAsync(project.Id, specs[index], cancellationToken);
                switch (verified)
                {
                    case bool:
                        break;
                    case SystemValidation invalid:
                        return invalid;
                    case SystemStorageError error:
                        return error;
                }
            }

            var granted = await GrantAsync(project, tenantId, tenantType, missing.Count, cancellationToken);
            switch (granted)
            {
                case string planSlug:
                    foreach (var index in missing)
                    {
                        var planned = PlanRegions(specs[index], planSlug, preferredRegion);
                        switch (planned)
                        {
                            case RegionPlan plan when specs[index].IsRegional
                                && await strong.WhyNotOfferedAsync(plan.Regions, cancellationToken) is { } reason:
                                return new SystemConflict(reason, StrongAuthority.NotOfferedCode);
                            case RegionPlan plan:
                                reservations.Add(Reservation(project.Id, tenantId, specs[index], plan.Regions));
                                break;
                            case SystemValidation invalid:
                                return invalid;
                            case PlanLimitExceeded exceeded:
                                return billingStore.MarkAssignedPlan(project.OwnerId, project.Id, exceeded);
                        }
                    }

                    break;
                case TenancyFeatureDisabled disabled:
                    return disabled;
                case PlanLimitExceeded exceeded:
                    return exceeded;
                case SystemStorageError error:
                    return error;
            }
        }

        var committed = await systemStore.CommitTenantReservationAsync(project.Id, tenantToCreate, rename, reservations, cancellationToken);
        if (committed is TenantReservationCommitted recorded)
        {
            await RecordReservationAsync(project.Id, tenantType, rename, recorded, actor);
        }

        return committed switch
        {
            TenantReservationCommitted done => new Reserved(done.Tenant ?? existingTenant, Merge(existing, done.Databases)),
            SystemConflict conflict => conflict,
            SystemValidation invalid => invalid,
            SystemStorageError error => error,
        };
    }

    private async ValueTask RecordReservationAsync(string projectId, string tenantType, TenantRename? rename, TenantReservationCommitted done, TenantAuditActor actor)
    {
        if (rename is { } renamed)
        {
            await audit.RecordAsync(
                projectId,
                actor,
                AuditActions.TenantRenamed,
                AuditTargets.Tenant,
                renamed.TenantId,
                AuditStore.Details(
                    ("from", renamed.PreviousName),
                    ("to", renamed.DisplayName)));
        }
        else if (done.Tenant is { } created)
        {
            await audit.RecordAsync(
                projectId,
                actor,
                AuditActions.TenantCreated,
                AuditTargets.Tenant,
                created.Id,
                AuditStore.Details(
                    ("type", tenantType),
                    ("databases", done.Databases.Count.ToString(CultureInfo.InvariantCulture))));
        }

        foreach (var database in done.Databases)
        {
            await audit.RecordAsync(
                projectId,
                actor,
                AuditActions.TenantDatabaseReserved,
                AuditTargets.Database,
                database.Name,
                AuditStore.Details(
                    ("id", database.Id),
                    ("tenant", database.Tenant?.TenantId),
                    ("environment", database.Tenant?.Environment),
                    ("service", database.Tenant?.Service),
                    ("template", database.Tenant?.Template),
                    ("version", database.Tenant?.Version?.ToString(CultureInfo.InvariantCulture)),
                    ("state", database.Tenant?.State),
                    ("regions", string.Join(',', database.Regions))));
        }
    }

    private async ValueTask<QuotaGrant> GrantAsync(
        ProjectInfo project,
        string tenantId,
        string tenantType,
        int adding,
        CancellationToken cancellationToken)
    {
        var feature = await PlatformFeatures.CheckAsync(features, PlatformFeatures.Databases, project.OwnerId, cancellationToken);
        return feature switch
        {
            PlatformFeatureEnabled => await billingStore.CheckTenantDatabaseQuotaAsync(
                    project.OwnerId,
                    project.Id,
                    tenantId,
                    string.Equals(tenantType, TenancyRules.PersonType, StringComparison.Ordinal),
                    adding,
                    cancellationToken) switch
                {
                    QuotaAvailable available => available.PlanSlug,
                    PlanLimitExceeded exceeded => exceeded,
                    BillingStorageError error => new SystemStorageError(error.Message),
                },
            PlatformFeatureDisabled => new TenancyFeatureDisabled(),
            SystemStorageError error => error,
        };
    }

    private async ValueTask<TenancyUpdateRoutedOutcome> VerifyAndSaveAsync(
        ProjectInfo project,
        TenancySettings settings,
        TenancySettings previous,
        TenantAuditActor actor,
        CancellationToken cancellationToken)
    {
        foreach (var type in settings.Types)
        {
            foreach (var spec in type.Databases ?? [])
            {
                var verified = await VerifySpecAsync(project.Id, spec, cancellationToken);
                switch (verified)
                {
                    case bool:
                        break;
                    case SystemValidation invalid:
                        return new SystemValidation($"Tenant type '{type.Key}': {invalid.Message}");
                    case SystemStorageError error:
                        return error;
                }
            }
        }

        var saved = await systemStore.SaveTenancySettingsAsync(project.Id, settings, cancellationToken);
        if (saved is TenancySettings changed && !SameSettings(previous, changed))
        {
            await audit.RecordAsync(
                project.Id,
                actor,
                AuditActions.TenancyUpdated,
                AuditTargets.Tenancy,
                project.Id,
                AuditStore.Details(
                    ("personal_databases", changed.PersonalDatabases ? "true" : "false"),
                    ("types", changed.Types.Count.ToString(CultureInfo.InvariantCulture)),
                    ("type_keys", string.Join(',', changed.Types.Select(static type => type.Key)))));
        }

        return saved switch
        {
            TenancySettings stored => stored,
            SystemConflict conflict => conflict,
            SystemStorageError error => error,
        };
    }

    private static bool SameSettings(TenancySettings previous, TenancySettings stored) =>
        JsonSerializer.SerializeToUtf8Bytes(previous, ServerJson.Options).AsSpan()
            .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(stored, ServerJson.Options));

    private async ValueTask<SpecVerification> VerifySpecAsync(string projectId, TenantDatabaseSpec spec, CancellationToken cancellationToken)
    {
        var regions = DatabaseRegions.ResolveRequested(spec.Regions, DatabaseRegions.KnownRegions(config, discovery));
        return regions switch
        {
            InvalidDatabaseRegions invalid => new SystemValidation(invalid.Message),
            ResolvedDatabaseRegions => await VerifyTemplateAsync(projectId, spec, cancellationToken),
        };
    }

    private async ValueTask<SpecVerification> VerifyTemplateAsync(string projectId, TenantDatabaseSpec spec, CancellationToken cancellationToken)
    {
        if (spec is not { Template: { } template, Version: { } version })
        {
            return true;
        }

        var exists = await systemStore.SchemaTemplateExistsAsync(projectId, template, version, cancellationToken);
        return exists switch
        {
            bool found when found => true,
            bool => new SystemValidation($"Schema template '{template}' version {version} does not exist in this project."),
            SystemStorageError error => error,
        };
    }

    private RegionPlanOutcome PlanRegions(TenantDatabaseSpec spec, string planSlug, string preferredRegion)
    {
        var resolved = DatabaseRegions.ResolveRequested(spec.Regions, DatabaseRegions.KnownRegions(config, discovery));
        var limit = PlanLimits.RegionsFor(planSlug);
        return resolved switch
        {
            InvalidDatabaseRegions invalid => new SystemValidation(invalid.Message),
            ResolvedDatabaseRegions chosen when limit is { } max && chosen.Regions.Count > max && spec.Regions is { } =>
                new PlanLimitExceeded(RegionsResource, planSlug, max, chosen.Regions.Count),
            ResolvedDatabaseRegions chosen when limit is { } max && chosen.Regions.Count > max =>
                new RegionPlan([.. chosen.Regions
                    .OrderByDescending(region => string.Equals(region, preferredRegion, StringComparison.OrdinalIgnoreCase))
                    .Take(max)]),
            ResolvedDatabaseRegions chosen => new RegionPlan(chosen.Regions),
        };
    }

    private static TenantDatabaseReservation Reservation(string projectId, string tenantId, TenantDatabaseSpec spec, IReadOnlyList<string> regions)
    {
        var id = TenantIdentity.DatabaseId(projectId, tenantId, spec);
        return new TenantDatabaseReservation(
            id,
            tenantId,
            TenantIdentity.DatabaseName(id),
            spec with { Regions = regions },
            regions,
            spec.Template is null ? SystemStore.TenantReadyState : SystemStore.TenantPendingState);
    }

    private static List<DatabaseInfo> Merge(DatabaseInfo?[] existing, IReadOnlyList<DatabaseInfo> created)
    {
        var pending = new Queue<DatabaseInfo>(created);
        List<DatabaseInfo> merged = [];
        foreach (var database in existing)
        {
            if (database is { } found)
            {
                merged.Add(found);
            }
            else if (pending.TryDequeue(out var next))
            {
                merged.Add(next);
            }
        }

        return merged;
    }

    private static bool MatchesPin(DatabaseInfo database, TenantDatabaseSpec spec) =>
        database.Tenant is { } binding
        && string.Equals(binding.Template, spec.Template, StringComparison.Ordinal)
        && binding.Version == spec.Version;

    private async ValueTask<TenantListOutcome> ListPageAsync(
        string projectId,
        TenantDirectoryRequest request,
        string? platformOwnerUserId,
        CancellationToken cancellationToken)
    {
        var consoleLookup = PlatformIdentity.IsPlatformProject(projectId) && platformOwnerUserId is { Length: > 0 };
        var fingerprint = Fingerprint(projectId, request.Search, request.Type, consoleLookup);
        string? engineCursor = null;
        if (request.Cursor is { } cursor)
        {
            if (!cursor.StartsWith(fingerprint + ".", StringComparison.Ordinal) || cursor.Length == fingerprint.Length + 1)
            {
                return new SystemValidation("cursor is invalid.");
            }

            engineCursor = cursor[(fingerprint.Length + 1)..];
        }

        var page = await systemStore.ListTenantsAsync(
            projectId,
            request.Search,
            request.Type,
            request.Limit,
            engineCursor,
            consoleLookup ? platformOwnerUserId : null,
            cancellationToken);
        return page switch
        {
            TenantListResponse items => items with { NextCursor = items.NextCursor is { } next ? fingerprint + "." + next : null },
            SystemValidation when engineCursor is { } => new SystemValidation("cursor is invalid."),
            SystemValidation invalid => invalid,
            SystemStorageError error => error,
        };
    }

    private static string Fingerprint(string projectId, string? search, string? type, bool consoleLookup)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{projectId}\u0000{search}\u0000{type}\u0000{(consoleLookup ? "1" : "0")}"));
        return Convert.ToHexStringLower(hash.AsSpan(0, 16));
    }
}
