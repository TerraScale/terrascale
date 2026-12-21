using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public readonly record struct MonthlyRequestsRecorded(string ProjectId, string Period, long RequestsCount);

public readonly record struct RequestsProjectGone(string ProjectId);

public readonly record struct RequestsRejected(string Reason);

public readonly union RequestsIncrementOutcome(MonthlyRequestsRecorded, RequestsProjectGone, RequestsRejected, BillingStorageError);

public readonly record struct ProjectOwner(string OwnerId);

public readonly union ProjectOwnerOutcome(ProjectOwner, BillingNotFound, BillingStorageError);

public sealed partial class BillingStore
{
    private const string UsageRequestsCol = "usage_requests";

    private const string AppliedBatchField = "applied_batch_id";

    public const string MonthlyRequestsResource = "monthly_requests";

    private const int MaxCachedQuotaEntries = 10_000;

    private static readonly TimeSpan RequestQuotaCacheTtl = TimeSpan.FromSeconds(20);

    private readonly KeyedGatePool _requestQuotaMissGates = new();
    private readonly KeyedGatePool _storageQuotaMissGates = new();

    public bool TryGetCachedProjectOwner(string projectId, [NotNullWhen(true)] out string? ownerId)
    {
        if (systemStore.TryGetCachedProject(projectId, out var project))
        {
            ownerId = project.OwnerId;
            return true;
        }

        ownerId = null;
        return false;
    }

    public bool TryGetCachedMonthlyRequestQuota(string ownerId, string projectId, out QuotaCheckOutcome outcome)
    {
        if (PlatformIdentity.IsPlatformProject(projectId))
        {
            outcome = PlatformExempt(MonthlyRequestsResource);
            return true;
        }

        if (_cache.HasProjectRequestQuotas && _cache.TryGetProjectRequestQuota((ownerId, projectId), out outcome))
        {
            return true;
        }

        if (!_cache.TryGetCachedProjectPlanOverride(projectId, out var overrideGrant) || overrideGrant is not null)
        {
            outcome = default;
            return false;
        }

        if (systemStore.TryIsKnownPlatformOwner(ownerId))
        {
            outcome = PlatformExempt(MonthlyRequestsResource);
            return true;
        }

        return _cache.TryGetAccountRequestQuota(ownerId, out outcome);
    }

    public bool TryGetCachedStorageQuota(string ownerId, string projectId, out QuotaCheckOutcome outcome)
    {
        if (PlatformIdentity.IsPlatformProject(projectId))
        {
            outcome = PlatformExempt(StorageResource);
            return true;
        }

        if (!_cache.TryGetCachedProjectPlanOverride(projectId, out var overrideGrant))
        {
            outcome = default;
            return false;
        }

        if (overrideGrant is not null)
        {
            if (string.Equals(overrideGrant.PlanSlug, PlatformPlanSlug, StringComparison.Ordinal))
            {
                outcome = PlatformExempt(StorageResource);
                return true;
            }

            return _cache.TryGetProjectStorageQuota(projectId, out outcome);
        }

        if (systemStore.TryIsKnownPlatformOwner(ownerId))
        {
            outcome = PlatformExempt(StorageResource);
            return true;
        }

        return _cache.TryGetStorageQuota(ownerId, out outcome);
    }

    public ValueTask<ProjectOwnerOutcome> ResolveProjectOwnerAsync(string projectId, CancellationToken cancellationToken)
    {
        if (systemStore.TryGetCachedProject(projectId, out var cached))
        {
            return ValueTask.FromResult<ProjectOwnerOutcome>(new ProjectOwner(cached.OwnerId));
        }

        return ResolveProjectOwnerSlowAsync(projectId, cancellationToken);
    }

    private async ValueTask<ProjectOwnerOutcome> ResolveProjectOwnerSlowAsync(string projectId, CancellationToken cancellationToken)
    {
        var found = await systemStore.GetProjectAsync(projectId, cancellationToken);
        return found switch
        {
            ProjectInfo project => new ProjectOwner(project.OwnerId),
            SystemNotFound nf => new BillingNotFound(nf.Message),
            SystemStorageError s => new BillingStorageError(s.Message),
        };
    }

    public ValueTask<QuotaCheckOutcome> CheckMonthlyRequestQuotaAsync(
        string ownerId,
        string projectId,
        CancellationToken cancellationToken)
    {
        if (PlatformIdentity.IsPlatformProject(projectId))
        {
            return ValueTask.FromResult<QuotaCheckOutcome>(PlatformExempt(MonthlyRequestsResource));
        }

        if (TryGetCachedMonthlyRequestQuota(ownerId, projectId, out var cached))
        {
            return ValueTask.FromResult(cached);
        }

        return CheckMonthlyRequestQuotaSlowAsync(ownerId, projectId, cancellationToken);
    }

    private async ValueTask<QuotaCheckOutcome> CheckMonthlyRequestQuotaSlowAsync(
        string ownerId,
        string projectId,
        CancellationToken cancellationToken)
    {
        await using var lease = await _requestQuotaMissGates.AcquireAsync(ownerId, cancellationToken);
        if (TryGetCachedMonthlyRequestQuota(ownerId, projectId, out var refreshed))
        {
            return refreshed;
        }

        while (true)
        {
            var ticket = _cache.BeginRequestQuotaLoad(ownerId);
            try
            {
                var now = timeProvider.GetUtcNow();
                var period = PeriodFor(now);
                var resolvedOutcome = await ResolveProjectPlanAsync(ownerId, projectId, cancellationToken);
                RequestTotalsOutcome totals = resolvedOutcome switch
                {
                    BillingStorageError => default(RequestTotals),
                    EffectiveProjectPlan { IsPlatformExempt: true } => default(RequestTotals),
                    EffectiveProjectPlan { Plan.Slug: "enterprise" } => default(RequestTotals),
                    EffectiveProjectPlan { Plan.Limits.MaxMonthlyRequests: <= 0 } => default(RequestTotals),
                    EffectiveProjectPlan { IsProjectOverride: true } or EffectiveProjectPlan { Plan.Slug: "scale" } =>
                        await SumProjectTotalsAsync([projectId], period, cancellationToken),
                    EffectiveProjectPlan => await SumAccountTotalsAsync(ownerId, period, cancellationToken),
                };
                QuotaCheckOutcome outcome = (resolvedOutcome, totals) switch
                {
                    (BillingStorageError error, _) => error,
                    (EffectiveProjectPlan, BillingStorageError error) => error,
                    (EffectiveProjectPlan { IsPlatformExempt: true } p, RequestTotals) =>
                        new QuotaAvailable(MonthlyRequestsResource, p.Plan.Slug, long.MaxValue, 0),
                    (EffectiveProjectPlan { Plan.Slug: "enterprise" } p, RequestTotals) =>
                        new QuotaAvailable(MonthlyRequestsResource, p.Plan.Slug, long.MaxValue, 0),
                    (EffectiveProjectPlan { Plan.Limits.MaxMonthlyRequests: <= 0 } p, RequestTotals) =>
                        new QuotaAvailable(MonthlyRequestsResource, p.Plan.Slug, long.MaxValue, 0),
                    (EffectiveProjectPlan { IsProjectOverride: false, OwnerBilling: { } billing }, RequestTotals counts) =>
                        await AccountQuotaAsync(billing, ownerId, period, counts.Total, cancellationToken),
                    (EffectiveProjectPlan p, RequestTotals counts) =>
                        Evaluate(MonthlyRequestsResource, p.Plan, p.Plan.Limits.MaxMonthlyRequests, counts.Total),
                };

                var localPersisted = totals is RequestTotals usage ? usage.Local : 0L;
                var nextMonth = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero).AddMonths(1);
                var scopeProject = resolvedOutcome is EffectiveProjectPlan { IsProjectOverride: true } or EffectiveProjectPlan { Plan.Slug: "scale" }
                    ? projectId
                    : null;
                QuotaCheckOutcome? current = outcome switch
                {
                    QuotaAvailable available => _cache.SetRequestQuota(ticket, scopeProject, available, localPersisted, nextMonth),
                    PlanLimitExceeded limit => _cache.SetRequestQuota(ticket, scopeProject,
                        new QuotaAvailable(limit.Resource, limit.PlanSlug, limit.Limit, limit.Used), localPersisted, nextMonth),
                    BillingStorageError failure => failure,
                };
                if (current is { } checkedQuota)
                {
                    return checkedQuota;
                }
            }
            finally
            {
                _cache.EndRequestQuotaLoad(ticket);
            }

            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    public ValueTask<QuotaCheckOutcome> CheckStorageQuotaCachedAsync(
        string ownerId,
        string projectId,
        CancellationToken cancellationToken)
    {
        if (TryGetCachedStorageQuota(ownerId, projectId, out var cached))
        {
            return ValueTask.FromResult(cached);
        }

        return CheckStorageQuotaSlowAsync(ownerId, projectId, cancellationToken);
    }

    private async ValueTask<QuotaCheckOutcome> CheckStorageQuotaSlowAsync(
        string ownerId,
        string projectId,
        CancellationToken cancellationToken)
    {
        var overrides = await LoadProjectPlanOverridesAsync(cancellationToken);
        if (overrides is BillingStorageError overrideError)
        {
            return overrideError;
        }

        var map = overrides switch
        {
            System.Collections.Frozen.FrozenDictionary<string, ProjectPlanOverrideRecord> loaded => loaded,
            BillingStorageError => throw new InvalidOperationException(),
        };
        if (map.ContainsKey(projectId))
        {
            await using var projectLease = await _storageQuotaMissGates.AcquireAsync("project:" + projectId, cancellationToken);
            if (_cache.TryGetProjectStorageQuota(projectId, out var refreshedProject))
            {
                return refreshedProject;
            }

            var projectTicket = _cache.BeginProjectStorageQuotaLoad(projectId);
            try
            {
                var now = timeProvider.GetUtcNow();
                var outcome = await CheckStorageQuotaAsync(ownerId, projectId, cancellationToken);
                if (IsCacheableQuota(outcome))
                {
                    _cache.SetProjectStorageQuota(projectTicket, outcome, now);
                }

                return outcome;
            }
            finally
            {
                _cache.EndProjectStorageQuotaLoad(projectTicket);
            }
        }

        await using var lease = await _storageQuotaMissGates.AcquireAsync(ownerId, cancellationToken);
        if (TryGetCachedStorageQuota(ownerId, projectId, out var refreshed))
        {
            return refreshed;
        }

        var ticket = _cache.BeginStorageQuotaLoad(ownerId);
        try
        {
            var now = timeProvider.GetUtcNow();
            var outcome = await CheckStorageQuotaAsync(ownerId, projectId, cancellationToken);
            if (IsCacheableQuota(outcome))
            {
                _cache.SetStorageQuota(ticket, outcome, now);
            }

            return outcome;
        }
        finally
        {
            _cache.EndStorageQuotaLoad(ticket);
        }
    }

    private static bool IsCacheableQuota(QuotaCheckOutcome outcome) =>
        outcome switch
        {
            QuotaAvailable => true,
            PlanLimitExceeded => true,
            BillingStorageError => false,
        };

    private string CurrentPeriod() => PeriodFor(timeProvider.GetUtcNow());

    private static string PeriodFor(DateTimeOffset utcNow) =>
        utcNow.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    private readonly record struct RequestTotals(long Total, long Local);
    private readonly union RequestTotalsOutcome(RequestTotals, BillingStorageError);

    private async ValueTask<CountOutcome> SumAccountRequestsAsync(string ownerId, string period, CancellationToken cancellationToken) =>
        await SumAccountTotalsAsync(ownerId, period, cancellationToken) switch
        {
            RequestTotals counts => counts.Total,
            BillingStorageError failure => failure,
        };

    private const string AccountRequests = "account_requests";

    private static string AccountMeterId(string bucket) => $"account_{RowHash(bucket)}";

    private static TransactionOperation AccountMeter(string owner, string period, string node, string bucket, long total, string? batch = null) =>
        new(TransactionOpKind.Upsert, StripeUsage, AccountMeterId(bucket), BuildObject(writer =>
        {
            writer.WriteString("subscription_id", $"account_{owner}");
            writer.WriteString("user_id", owner);
            writer.WriteString("period", period);
            writer.WriteString("node_id", node);
            writer.WriteString("kind", AccountRequests);
            writer.WriteNumber("quantity", total);
            writer.WriteString(AppliedBatchField, batch);
        }));

    private async ValueTask<RequestTotalsOutcome> SumAccountTotalsAsync(string ownerId, string period, CancellationToken ct)
    {
        var overrides = await LoadProjectPlanOverridesAsync(ct);
        if (overrides is BillingStorageError overrideError)
        {
            return overrideError;
        }

        var map = overrides switch
        {
            System.Collections.Frozen.FrozenDictionary<string, ProjectPlanOverrideRecord> loaded => loaded,
            BillingStorageError => throw new InvalidOperationException(),
        };
        if (map.Count > 0)
        {
            var ids = await ListCustomerProjectIdsAsync(ownerId, ct);
            if (ids is BillingStorageError idsError)
            {
                return idsError;
            }

            var owned = ids switch
            {
                string[] list => list,
                BillingStorageError => throw new InvalidOperationException(),
            };
            var hasOverride = false;
            for (var i = 0; i < owned.Length; i++)
            {
                if (map.ContainsKey(owned[i]))
                {
                    hasOverride = true;
                    break;
                }
            }

            if (hasOverride)
            {
                var unoverridden = new List<string>(owned.Length);
                for (var i = 0; i < owned.Length; i++)
                {
                    if (!map.ContainsKey(owned[i]))
                    {
                        unoverridden.Add(owned[i]);
                    }
                }

                return unoverridden.Count == 0
                    ? default(RequestTotals)
                    : await SumProjectTotalsAsync(unoverridden.ToArray(), period, ct);
            }
        }

        if (_cache.IsLegacyUsageAbsent)
        {
            return await SumProjectTotalsAsync([], period, ct, ownerId);
        }

        var legacyIds = await ListCustomerProjectIdsAsync(ownerId, ct);
        return legacyIds switch
        {
            string[] projects => await SumProjectTotalsAsync(projects, period, ct, ownerId),
            BillingStorageError failure => failure,
        };
    }

    private async ValueTask<GroupedTotalsOutcome> AccountNodesAsync(string owner, string period, CancellationToken ct)
    {
        var request = new AggregateRequest(
            Where: new FilterNode(FilterOperator.And, Children:
                [Eq("subscription_id", $"account_{owner}"), Eq("period", period), Eq("kind", AccountRequests)]),
            GroupBy: ["node_id"],
            Metrics: [new AggregateMetric("total", AggregateFunction.Sum, "quantity")]);
        return await engine.AggregateAsync(Db, StripeUsage, request, ct) switch
        {
            AggregateResponse response => CollectAccountNodes(response),
            CollectionNotFound nf => Failed(nf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private static Dictionary<string, long> CollectAccountNodes(AggregateResponse response)
    {
        var totals = new Dictionary<string, long>(response.Rows.Count, StringComparer.Ordinal);
        Collect(totals, response, "node_id", "total");
        return totals;
    }

    private async ValueTask<RequestTotalsOutcome> SumProjectTotalsAsync(string[] projects, string period, CancellationToken ct, string? owner = null)
    {
        var current = owner is null
            ? await SumPeriodRequestsAsync(UsageRequestsCol, projects, period, ct, "node_id")
            : await AccountNodesAsync(owner, period, ct);
        if (current is BillingStorageError currentError)
        {
            return currentError;
        }

        var nodes = current switch
        {
            Dictionary<string, long> map => map,
            BillingStorageError => throw new InvalidOperationException(),
        };
        var currentTotal = SumValues(nodes);
        if (_cache.IsLegacyUsageAbsent)
        {
            return new RequestTotals(currentTotal, nodes.GetValueOrDefault(engine.NodeId));
        }

        var legacy = await SumPeriodRequestsAsync(LegacyUsageCol, projects, period, ct);
        return legacy switch
        {
            Dictionary<string, long> unfolded => new RequestTotals(currentTotal + SumValues(unfolded), nodes.GetValueOrDefault(engine.NodeId)),
            BillingStorageError error => error,
        };
    }

    private static long SumValues(Dictionary<string, long> map)
    {
        var total = 0L;
        foreach (var value in map.Values)
        {
            total += value;
        }

        return total;
    }

    public async ValueTask<RequestsIncrementOutcome> ApplyRequestBatchAsync(
        string projectId,
        string period,
        string batch,
        OriginUsage delta,
        CancellationToken cancellationToken)
    {
        if (delta.Requests < 0 || batch.Length == 0)
        {
            return new RequestsRejected("Request batches must have an id and a non-negative count.");
        }

        var bucketId = RequestsBucketId(projectId, period, engine.NodeId);
        var found = await engine.GetDocumentAsync(Db, UsageRequestsCol, bucketId, cancellationToken: cancellationToken);
        RequestsIncrementOutcome result = found switch
        {
            StoredDocument bucket when string.Equals(OptionalString(bucket.Data, AppliedBatchField), batch, StringComparison.Ordinal) =>
                new MonthlyRequestsRecorded(projectId, period, RequiredLong(bucket.Data, "requests_count")),
            StoredDocument bucket => await CommitMeterAsync(projectId, period, batch, delta, bucketId, bucket, cancellationToken),
            DocumentNotFound => await CommitMeterAsync(projectId, period, batch, delta, bucketId, null, cancellationToken),
            CollectionNotFound nf => Failed(nf),
            EngineValidationFailure v => new RequestsRejected(v.Message),
            StorageFailure s => Failed(s),
        };
        return result is RequestsProjectGone && delta.Requests > 0 && !PlatformIdentity.IsPlatformProject(projectId)
            ? await ApplyDeletedProjectBatchAsync(projectId, period, bucketId, batch, delta, cancellationToken)
            : result;
    }

    private async ValueTask<RequestsIncrementOutcome> ApplyDeletedProjectBatchAsync(
        string projectId, string period, string bucket, string batch, OriginUsage delta, CancellationToken ct)
    {
        var id = AccountMeterId(bucket);
        var prior = await ReadMeterAsync(id, ct);
        return prior switch
        {
            BillingStorageError failure => failure,
            BillingNotFound when delta.OwnerId is { Length: > 0 } owner =>
                await AddMeterAsync(id, AccountMeter(owner, period, engine.NodeId, bucket, delta.Requests, batch).Data!.Value, ct) is { } error
                    ? error
                    : new MonthlyRequestsRecorded(projectId, period, delta.Requests),
            BillingNotFound => new RequestsProjectGone(projectId),
            StoredDocument doc when OptionalString(doc.Data, AppliedBatchField) == batch =>
                new MonthlyRequestsRecorded(projectId, period, RequiredLong(doc.Data, "quantity")),
            StoredDocument doc => await engine.UpdateDocumentAsync(Db, StripeUsage, id, BuildObject(writer =>
            {
                writer.WriteString(AppliedBatchField, batch);
                writer.WriteNumber("quantity", RequiredLong(doc.Data, "quantity") + delta.Requests);
            }), partial: true, cancellationToken: ct) switch
            {
                StoredDocument saved => new MonthlyRequestsRecorded(projectId, period, RequiredLong(saved.Data, "quantity")),
                UniqueConstraintFailure u => Failed(u),
                ForeignKeyFailure fk => Failed(fk),
                DocumentNotFound nf => Failed(nf),
                CollectionNotFound nf => Failed(nf),
                EngineValidationFailure v => Failed(v),
                StorageFailure s => Failed(s),
            },
        };
    }

    private static void WriteUsage(Utf8JsonWriter writer, IReadOnlyDictionary<string, JsonElement>? previous, OriginUsage delta)
    {
        long Prior(string field) => previous is null ? 0 : OptionalLong(previous, field) ?? 0;

        writer.WriteNumber("requests_count", Prior("requests_count") + delta.Requests);
        writer.WriteNumber("rows_read", Prior("rows_read") + delta.RowsRead);
        writer.WriteNumber("rows_written", Prior("rows_written") + delta.RowsWritten);
        writer.WriteNumber("frames", Prior("frames") + delta.Frames);
        writer.WriteNumber("bytes_in", Prior("bytes_in") + delta.BytesIn);
        writer.WriteNumber("bytes_out", Prior("bytes_out") + delta.BytesOut);
    }

    public static string RequestsBucketId(string projectId, string period, string nodeId)
    {
        var node = Identifiers.IsValidDocumentId(nodeId) && nodeId.Length <= 64
            ? nodeId
            : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(nodeId)))[..32];
        return $"{projectId}_{period}_{node}";
    }

    private async ValueTask<RequestsIncrementOutcome> ToRequestsOutcomeAsync(
        string projectId,
        string period,
        WriteDocumentOutcome write,
        CancellationToken cancellationToken) =>
        write switch
        {
            StoredDocument doc => new MonthlyRequestsRecorded(projectId, period, RequiredLong(doc.Data, "requests_count")),
            ForeignKeyFailure fk => await ProjectGoneOrFailedAsync(projectId, fk, cancellationToken),
            EngineValidationFailure v => new RequestsRejected(v.Message),
            UniqueConstraintFailure u => Failed(u),
            DocumentNotFound dnf => Failed(dnf),
            CollectionNotFound nf => Failed(nf),
            StorageFailure s => Failed(s),
        };

    private async ValueTask<RequestsIncrementOutcome> ProjectGoneOrFailedAsync(
        string projectId,
        ForeignKeyFailure foreignKey,
        CancellationToken cancellationToken)
    {
        var project = await engine.GetDocumentAsync(Db, ProjectsCol, projectId, cancellationToken: cancellationToken);
        return project switch
        {
            DocumentNotFound => new RequestsProjectGone(projectId),
            EngineValidationFailure v => new RequestsRejected(v.Message),
            StoredDocument => Failed(foreignKey),
            CollectionNotFound nf => Failed(nf),
            StorageFailure s => Failed(s),
        };
    }

    private static long AggregateLong(AggregateResponse response, string metric) =>
        response.Rows is [var row, ..] && row.TryGetValue(metric, out var element)
        && element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var value)
            ? value
            : 0;

    private static JsonElement StringArray(string[] values) =>
        BuildElement(writer =>
        {
            writer.WriteStartArray();
            for (var i = 0; i < values.Length; i++)
            {
                writer.WriteStringValue(values[i]);
            }
            writer.WriteEndArray();
        });
}
