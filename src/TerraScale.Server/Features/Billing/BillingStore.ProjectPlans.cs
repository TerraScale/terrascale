using System.Collections.Frozen;
using System.Globalization;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public readonly record struct ProjectPlanConflict(string Code, string Message);

public readonly record struct ProjectPlanInvalid(string Message);

public readonly record struct ProjectPlanCleared(bool Changed, string? OwnerId);

public readonly union ProjectPlanListOutcome(IReadOnlyList<ProjectPlanOverrideInfo>, BillingStorageError);

public readonly union ProjectPlanGetOutcome(ProjectPlanOverrideInfo, BillingNotFound, BillingStorageError);

public readonly union ProjectPlanSetOutcome(ProjectPlanOverrideInfo, BillingNotFound, ProjectPlanConflict, ProjectPlanInvalid, BillingStorageError);

public readonly union ProjectPlanClearOutcome(ProjectPlanCleared, BillingNotFound, ProjectPlanConflict, ProjectPlanInvalid, BillingStorageError);

public sealed partial class BillingStore
{
    public const string ProjectPlanOverridesCol = "project_plan_overrides";
    internal const string PlatformPlanSlug = "platform";
    internal const string PlatformPlanName = "Platform";
    private const int MaxOverrideNoteLength = 200;

    internal static readonly PlanLimits PlatformUnlimitedLimits = new(-1, -1, -1, -1L, -1L)
    {
        MaxRegionsPerDatabase = null,
    };

    internal static readonly PlanInfo PlatformPlan = new(
        PlatformPlanSlug,
        PlatformPlanSlug,
        PlatformPlanName,
        0L,
        "usd",
        null,
        PlatformUnlimitedLimits);

    internal static readonly string[] AllowedOverridePlanSlugs =
    [
        FreePlanSlug,
        "hobby",
        "pro",
        "enterprise",
        PlatformPlanSlug,
    ];

    internal sealed record ProjectPlanOverrideRecord(
        string ProjectId,
        string PlanSlug,
        string GrantedBy,
        DateTimeOffset UpdatedAt,
        string? Note);

    internal readonly record struct EffectiveProjectPlan(
        PlanInfo Plan,
        bool IsPlatformExempt,
        bool IsProjectOverride,
        AccountBilling? OwnerBilling);

    private readonly union ProjectPlanMapOutcome(FrozenDictionary<string, ProjectPlanOverrideRecord>, BillingStorageError);

    private readonly union EffectiveProjectPlanOutcome(EffectiveProjectPlan, BillingStorageError);

    internal static AccountBilling PlatformOwnerAccountBilling(string userId) =>
        new(
            new SubscriptionInfo(
                PlatformPlanSlug,
                userId,
                PlatformPlanSlug,
                PlatformPlanName,
                ActiveStatus,
                null,
                null,
                null,
                false,
                PlatformUnlimitedLimits),
            PlatformPlan,
            BlocksCheckout: true,
            LiveSubscriptions: [],
            SharedCustomer: false,
            IsPlatformOwner: true);

    private static bool IsAllowedOverridePlanSlug(string slug) =>
        slug is FreePlanSlug or "hobby" or "pro" or "enterprise" or PlatformPlanSlug;

    private ValueTask<ProjectPlanMapOutcome> LoadProjectPlanOverridesAsync(CancellationToken cancellationToken)
    {
        if (_cache.FindProjectPlanOverrides(out var epoch) is { } cached)
        {
            return ValueTask.FromResult<ProjectPlanMapOutcome>(cached);
        }

        return LoadProjectPlanOverridesSlowAsync(epoch, cancellationToken);
    }

    private async ValueTask<ProjectPlanMapOutcome> LoadProjectPlanOverridesSlowAsync(long epoch, CancellationToken cancellationToken)
    {
        var docs = await ListAllDocsAsync(
            ProjectPlanOverridesCol,
            NotNull("plan_slug"),
            ["project_id", "plan_slug", "granted_by", "note", "updated_at"],
            cancellationToken,
            missingIsEmpty: true);
        if (docs is BillingStorageError error)
        {
            return error;
        }

        var items = docs switch
        {
            IReadOnlyList<StoredDocument> list => list,
            BillingStorageError => throw new InvalidOperationException(),
        };
        var map = new Dictionary<string, ProjectPlanOverrideRecord>(items.Count, StringComparer.Ordinal);
        for (var i = 0; i < items.Count; i++)
        {
            if (OverrideFromDocument(items[i]) is { } record)
            {
                map[record.ProjectId] = record;
            }
        }

        return _cache.RememberProjectPlanOverrides(map.ToFrozenDictionary(StringComparer.Ordinal), epoch);
    }

    private static ProjectPlanOverrideRecord? OverrideFromDocument(StoredDocument doc)
    {
        var projectId = OptionalString(doc.Data, "project_id") ?? doc.Id;
        var slug = OptionalString(doc.Data, "plan_slug");
        if (projectId.Length == 0 || slug is not { Length: > 0 } || !IsAllowedOverridePlanSlug(slug))
        {
            return null;
        }

        return new ProjectPlanOverrideRecord(
            projectId,
            slug,
            OptionalString(doc.Data, "granted_by") ?? string.Empty,
            OptionalDate(doc.Data, "updated_at") ?? doc.UpdatedAt,
            OptionalString(doc.Data, "note"));
    }

    private static PlanInfo? ResolveOverridePlanInfo(string slug, CachedPlans plans) =>
        string.Equals(slug, PlatformPlanSlug, StringComparison.Ordinal)
            ? PlatformPlan
            : plans.BySlug.GetValueOrDefault(slug);

    private async ValueTask<EffectiveProjectPlanOutcome> ResolveProjectPlanAsync(
        string ownerId,
        string projectId,
        CancellationToken cancellationToken)
    {
        if (PlatformIdentity.IsPlatformProject(projectId))
        {
            return new EffectiveProjectPlan(PlatformPlan, IsPlatformExempt: true, IsProjectOverride: false, OwnerBilling: null);
        }

        var overrides = await LoadProjectPlanOverridesAsync(cancellationToken);
        if (overrides is BillingStorageError overrideError)
        {
            return overrideError;
        }

        var map = overrides switch
        {
            FrozenDictionary<string, ProjectPlanOverrideRecord> loaded => loaded,
            BillingStorageError => throw new InvalidOperationException(),
        };
        if (map.TryGetValue(projectId, out var grant))
        {
            if (string.Equals(grant.PlanSlug, PlatformPlanSlug, StringComparison.Ordinal))
            {
                return new EffectiveProjectPlan(PlatformPlan, IsPlatformExempt: true, IsProjectOverride: true, OwnerBilling: null);
            }

            var plans = await LoadCachedPlansAsync(cancellationToken);
            return plans switch
            {
                CachedPlans loaded when ResolveOverridePlanInfo(grant.PlanSlug, loaded) is { } plan =>
                    new EffectiveProjectPlan(plan, IsPlatformExempt: false, IsProjectOverride: true, OwnerBilling: null),
                CachedPlans => new BillingStorageError($"Assigned plan '{grant.PlanSlug}' is missing."),
                BillingStorageError error => error,
            };
        }

        return await ReadAccountBillingAsync(ownerId, cancellationToken) switch
        {
            AccountBilling { IsPlatformOwner: true } owner =>
                new EffectiveProjectPlan(PlatformPlan, IsPlatformExempt: true, IsProjectOverride: false, OwnerBilling: owner),
            AccountBilling account =>
                new EffectiveProjectPlan(account.Effective, IsPlatformExempt: false, IsProjectOverride: false, OwnerBilling: account),
            BillingNotFound nf => new BillingStorageError(nf.Message),
            BillingStorageError s => s,
        };
    }

    public async ValueTask<ProjectPlanListOutcome> ListProjectPlanOverridesAsync(CancellationToken cancellationToken)
    {
        var overrides = await LoadProjectPlanOverridesAsync(cancellationToken);
        if (overrides is BillingStorageError overrideError)
        {
            return overrideError;
        }

        var plansOutcome = await LoadCachedPlansAsync(cancellationToken);
        if (plansOutcome is BillingStorageError planError)
        {
            return planError;
        }

        var map = overrides switch
        {
            FrozenDictionary<string, ProjectPlanOverrideRecord> loaded => loaded,
            BillingStorageError => throw new InvalidOperationException(),
        };
        var plans = plansOutcome switch
        {
            CachedPlans loaded => loaded,
            BillingStorageError => throw new InvalidOperationException(),
        };
        var results = new List<ProjectPlanOverrideInfo>(map.Count);
        foreach (var record in map.Values
            .OrderByDescending(static item => item.UpdatedAt)
            .ThenBy(static item => item.ProjectId, StringComparer.Ordinal))
        {
            if (ResolveOverridePlanInfo(record.PlanSlug, plans) is not { } plan)
            {
                continue;
            }

            var projectOutcome = await systemStore.GetProjectAsync(record.ProjectId, cancellationToken);
            switch (projectOutcome)
            {
                case ProjectInfo project:
                    results.Add(ToOverrideInfo(record, project, plan));
                    break;
                case SystemNotFound:
                    break;
                case SystemStorageError error:
                    return new BillingStorageError(error.Message);
            }
        }

        return results;
    }

    public async ValueTask<ProjectPlanGetOutcome> GetProjectPlanOverrideAsync(string projectId, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(projectId))
        {
            return new BillingNotFound($"Project '{projectId}' not found.");
        }

        var overrides = await LoadProjectPlanOverridesAsync(cancellationToken);
        if (overrides is BillingStorageError overrideError)
        {
            return overrideError;
        }

        var map = overrides switch
        {
            FrozenDictionary<string, ProjectPlanOverrideRecord> loaded => loaded,
            BillingStorageError => throw new InvalidOperationException(),
        };
        if (!map.TryGetValue(projectId, out var record))
        {
            return new BillingNotFound($"Project '{projectId}' has no plan override.");
        }

        var plansOutcome = await LoadCachedPlansAsync(cancellationToken);
        if (plansOutcome is BillingStorageError planError)
        {
            return planError;
        }

        var plans = plansOutcome switch
        {
            CachedPlans loaded => loaded,
            BillingStorageError => throw new InvalidOperationException(),
        };
        if (ResolveOverridePlanInfo(record.PlanSlug, plans) is not { } plan)
        {
            return new BillingStorageError($"Assigned plan '{record.PlanSlug}' is missing.");
        }

        return await systemStore.GetProjectAsync(projectId, cancellationToken) switch
        {
            ProjectInfo project => ToOverrideInfo(record, project, plan),
            SystemNotFound nf => new BillingNotFound(nf.Message),
            SystemStorageError error => new BillingStorageError(error.Message),
        };
    }

    public async ValueTask<ProjectPlanSetOutcome> SetProjectPlanOverrideAsync(
        string projectId,
        string? rawPlanSlug,
        string grantedBy,
        string? rawNote,
        CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(projectId))
        {
            return new ProjectPlanInvalid("Enter a valid project ID.");
        }

        if (PlatformIdentity.IsPlatformProject(projectId))
        {
            return new ProjectPlanConflict(
                "platform_project_unlimited",
                "The internal terrascale project is always unlimited and cannot be assigned a plan override.");
        }

        var slug = rawPlanSlug?.Trim().ToLowerInvariant() ?? string.Empty;
        if (!IsAllowedOverridePlanSlug(slug))
        {
            return new ProjectPlanInvalid("planSlug must be one of free, hobby, pro, enterprise, or platform.");
        }

        var note = rawNote is { Length: > 0 } text && text.Trim() is { Length: > 0 } trimmed ? trimmed : null;
        if (note is { Length: > MaxOverrideNoteLength })
        {
            return new ProjectPlanInvalid($"note must be at most {MaxOverrideNoteLength} characters.");
        }

        var projectOutcome = await systemStore.GetProjectAsync(projectId, cancellationToken);
        if (projectOutcome is SystemNotFound missing)
        {
            return new BillingNotFound(missing.Message);
        }

        if (projectOutcome is SystemStorageError projectError)
        {
            return new BillingStorageError(projectError.Message);
        }

        var project = projectOutcome switch
        {
            ProjectInfo found => found,
            SystemNotFound or SystemStorageError => throw new InvalidOperationException(),
        };
        var plansOutcome = await LoadCachedPlansAsync(cancellationToken);
        if (plansOutcome is BillingStorageError planError)
        {
            return planError;
        }

        var plans = plansOutcome switch
        {
            CachedPlans loaded => loaded,
            BillingStorageError => throw new InvalidOperationException(),
        };
        if (ResolveOverridePlanInfo(slug, plans) is not { } plan)
        {
            return new BillingStorageError($"Plan '{slug}' is unavailable.");
        }

        var now = timeProvider.GetUtcNow();
        var payload = BuildObject(writer =>
        {
            writer.WriteString("project_id", project.Id);
            writer.WriteString("plan_slug", plan.Slug);
            writer.WriteString("granted_by", grantedBy);
            if (note is not null)
            {
                writer.WriteString("note", note);
            }
            else
            {
                writer.WriteNull("note");
            }

            writer.WriteString("updated_at", now.ToString("O", CultureInfo.InvariantCulture));
        });
        var saved = await engine.UpsertDocumentAsync(Db, ProjectPlanOverridesCol, project.Id, payload, cancellationToken);
        return saved switch
        {
            StoredDocument => FinishSetOverride(new ProjectPlanOverrideRecord(project.Id, plan.Slug, grantedBy, now, note), project, plan),
            ForeignKeyFailure => new BillingNotFound($"Project '{project.Id}' not found."),
            CollectionNotFound nf => Failed(nf),
            DocumentNotFound nf => Failed(nf),
            EngineValidationFailure v => new ProjectPlanInvalid(v.Message),
            UniqueConstraintFailure u => Failed(u),
            StorageFailure s => Failed(s),
        };
    }

    private ProjectPlanOverrideInfo FinishSetOverride(ProjectPlanOverrideRecord record, ProjectInfo project, PlanInfo plan)
    {
        _cache.InvalidateProjectPlanOverrides();
        return ToOverrideInfo(record, project, plan);
    }

    public async ValueTask<ProjectPlanClearOutcome> ClearProjectPlanOverrideAsync(
        string projectId,
        CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(projectId))
        {
            return new ProjectPlanInvalid("Enter a valid project ID.");
        }

        if (PlatformIdentity.IsPlatformProject(projectId))
        {
            return new ProjectPlanConflict(
                "platform_project_unlimited",
                "The internal terrascale project is always unlimited and has no plan override.");
        }

        var deleted = await engine.DeleteDocumentAsync(Db, ProjectPlanOverridesCol, projectId, cancellationToken);
        return deleted switch
        {
            DocumentDeleted => await FinishClearedOverrideAsync(projectId, cancellationToken),
            DocumentNotFound => await systemStore.GetProjectAsync(projectId, cancellationToken) switch
            {
                ProjectInfo found => new ProjectPlanCleared(false, found.OwnerId),
                SystemNotFound nf => new BillingNotFound(nf.Message),
                SystemStorageError error => new BillingStorageError(error.Message),
            },
            CollectionNotFound nf => Failed(nf),
            ForeignKeyFailure fk => Failed(fk),
            StorageFailure s => Failed(s),
        };
    }

    private async ValueTask<ProjectPlanClearOutcome> FinishClearedOverrideAsync(string projectId, CancellationToken cancellationToken)
    {
        _cache.InvalidateProjectPlanOverrides();
        var ownerId = await systemStore.GetProjectAsync(projectId, cancellationToken) switch
        {
            ProjectInfo found => found.OwnerId,
            SystemNotFound or SystemStorageError => null,
        };
        return new ProjectPlanCleared(true, ownerId);
    }

    private static ProjectPlanOverrideInfo ToOverrideInfo(ProjectPlanOverrideRecord record, ProjectInfo project, PlanInfo plan) =>
        new(
            record.ProjectId,
            project.Name,
            project.OwnerId,
            plan.Slug,
            plan.Name,
            plan.Limits,
            record.GrantedBy,
            record.UpdatedAt,
            record.Note);

    private async ValueTask<IdListOutcome> ListUnoverriddenCustomerProjectIdsAsync(string ownerId, CancellationToken cancellationToken)
    {
        var overrides = await LoadProjectPlanOverridesAsync(cancellationToken);
        if (overrides is BillingStorageError overrideError)
        {
            return overrideError;
        }

        var ids = await ListCustomerProjectIdsAsync(ownerId, cancellationToken);
        if (ids is BillingStorageError idsError)
        {
            return idsError;
        }

        var map = overrides switch
        {
            FrozenDictionary<string, ProjectPlanOverrideRecord> loaded => loaded,
            BillingStorageError => throw new InvalidOperationException(),
        };
        var projectIds = ids switch
        {
            string[] list => list,
            BillingStorageError => throw new InvalidOperationException(),
        };
        if (map.Count == 0 || projectIds.Length == 0)
        {
            return projectIds;
        }

        var filtered = new List<string>(projectIds.Length);
        for (var i = 0; i < projectIds.Length; i++)
        {
            if (!map.ContainsKey(projectIds[i]))
            {
                filtered.Add(projectIds[i]);
            }
        }

        return filtered.ToArray();
    }

    private async ValueTask<StorageSumOutcome> MeasureSingleProjectStorageAsync(string projectId, CancellationToken cancellationToken) =>
        await storageMeter.MeasureAsync([projectId], cancellationToken) switch
        {
            IReadOnlyDictionary<string, ProjectStorage> measured when measured.TryGetValue(projectId, out var storage) =>
                new StorageBreakdownBytes(storage.Files.TotalBytes, storage.Databases.DatabaseBytes, storage.Databases.BackupBytes),
            IReadOnlyDictionary<string, ProjectStorage> => new StorageBreakdownBytes(0, 0, 0),
            BillingStorageError error => error,
        };
}
