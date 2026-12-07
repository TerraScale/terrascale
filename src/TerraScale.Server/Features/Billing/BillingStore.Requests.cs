using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Storage;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public readonly record struct MonthlyRequestsRecorded(string ProjectId, string Period, long RequestsCount);

public readonly union RequestsIncrementOutcome(MonthlyRequestsRecorded, BillingStorageError);

public readonly record struct ProjectOwner(string OwnerId);

public readonly union ProjectOwnerOutcome(ProjectOwner, BillingNotFound, BillingStorageError);

public sealed partial class BillingStore
{
    private const string UsageRequestsCol = "usage_requests";

    public const string MonthlyRequestsResource = "monthly_requests";

    private const int MaxCachedQuotaEntries = 10_000;

    private static readonly TimeSpan RequestQuotaCacheTtl = TimeSpan.FromSeconds(20);

    private readonly SemaphoreSlim _requestsGate = new(1, 1);
    private readonly Lock _quotaCacheLock = new();
    private readonly Dictionary<string, CachedQuota> _requestQuotaCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CachedQuota> _storageQuotaCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CachedOwner> _projectOwnerCache = new(StringComparer.Ordinal);

    private readonly record struct CachedQuota(QuotaCheckOutcome Outcome, DateTimeOffset ExpiresAt);

    private readonly record struct CachedOwner(string OwnerId, DateTimeOffset ExpiresAt);

    public async ValueTask<ProjectOwnerOutcome> ResolveProjectOwnerAsync(string projectId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        lock (_quotaCacheLock)
        {
            if (_projectOwnerCache.TryGetValue(projectId, out var cached) && cached.ExpiresAt > now)
            {
                return new ProjectOwner(cached.OwnerId);
            }
        }

        var found = await engine.GetDocumentAsync(Db, ProjectsCol, projectId, cancellationToken: cancellationToken);
        ProjectOwnerOutcome outcome = found switch
        {
            StoredDocument doc => new ProjectOwner(RequiredString(doc.Data, "owner_id")),
            DocumentNotFound => new BillingNotFound($"Project '{projectId}' not found."),
            EngineValidationFailure => new BillingNotFound($"Project '{projectId}' not found."),
            CollectionNotFound nf => Failed(nf),
            StorageFailure s => Failed(s),
        };
        if (outcome is ProjectOwner owner)
        {
            lock (_quotaCacheLock)
            {
                TrimCache(_projectOwnerCache);
                _projectOwnerCache[projectId] = new CachedOwner(owner.OwnerId, now + RequestQuotaCacheTtl);
            }
        }

        return outcome;
    }

    public async ValueTask<QuotaCheckOutcome> CheckMonthlyRequestQuotaAsync(
        string ownerId,
        string projectId,
        CancellationToken cancellationToken)
    {
        if (PlatformIdentity.IsPlatformProject(projectId))
        {
            return PlatformExempt(MonthlyRequestsResource);
        }

        var now = timeProvider.GetUtcNow();
        var cacheKey = string.Concat(ownerId, "/", projectId);
        lock (_quotaCacheLock)
        {
            if (_requestQuotaCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > now)
            {
                return cached.Outcome;
            }
        }

        var plan = await ResolveEffectivePlanAsync(ownerId, cancellationToken);
        var outcome = plan switch
        {
            PlanInfo info => Evaluate(
                MonthlyRequestsResource,
                info,
                info.Limits.MaxMonthlyRequests,
                await SumProjectRequestsAsync(projectId, CurrentPeriod(), cancellationToken)),
            BillingNotFound nf => new BillingStorageError(nf.Message),
            BillingStorageError s => s,
        };
        var cacheable = outcome switch
        {
            QuotaAvailable => true,
            PlanLimitExceeded => true,
            BillingStorageError => false,
        };
        if (cacheable)
        {
            lock (_quotaCacheLock)
            {
                TrimCache(_requestQuotaCache);
                _requestQuotaCache[cacheKey] = new CachedQuota(outcome, now + RequestQuotaCacheTtl);
            }
        }

        return outcome;
    }

    public async ValueTask<QuotaCheckOutcome> CheckStorageQuotaCachedAsync(
        string ownerId,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        lock (_quotaCacheLock)
        {
            if (_storageQuotaCache.TryGetValue(ownerId, out var cached) && cached.ExpiresAt > now)
            {
                return cached.Outcome;
            }
        }

        var outcome = await CheckStorageQuotaAsync(ownerId, cancellationToken);
        var cacheable = outcome switch
        {
            QuotaAvailable => true,
            PlanLimitExceeded => true,
            BillingStorageError => false,
        };
        if (cacheable)
        {
            lock (_quotaCacheLock)
            {
                TrimCache(_storageQuotaCache);
                _storageQuotaCache[ownerId] = new CachedQuota(outcome, now + RequestQuotaCacheTtl);
            }
        }

        return outcome;
    }

    private string CurrentPeriod() =>
        timeProvider.GetUtcNow().ToString("yyyy-MM", CultureInfo.InvariantCulture);

    private async ValueTask<CountOutcome> SumProjectRequestsAsync(string projectId, string period, CancellationToken cancellationToken)
    {
        var filter = new FilterNode(FilterOperator.And, Children: [Eq("project_id", projectId), Eq("period", period)]);
        var nodes = await SumFieldAsync(UsageRequestsCol, filter, "requests_count", cancellationToken);
        var legacy = await SumFieldAsync(UsageCol, filter, "requests_count", cancellationToken);
        return nodes switch
        {
            long n => legacy switch
            {
                long l => n + l,
                BillingStorageError s => s,
            },
            BillingStorageError s => s,
        };
    }

    private static void TrimCache<T>(Dictionary<string, T> cache)
    {
        if (cache.Count >= MaxCachedQuotaEntries)
        {
            cache.Clear();
        }
    }

    public async ValueTask<RequestsIncrementOutcome> IncrementMonthlyRequestsAsync(
        string projectId,
        string period,
        long delta,
        CancellationToken cancellationToken)
    {
        if (delta < 0)
        {
            return new BillingStorageError("Request count delta must not be negative.");
        }

        await _requestsGate.WaitAsync(cancellationToken);
        try
        {
            var bucketId = RequestsBucketId(projectId, period, engine.NodeId);
            var found = await engine.GetDocumentAsync(Db, UsageRequestsCol, bucketId, cancellationToken: cancellationToken);
            return found switch
            {
                StoredDocument bucket => ToRequestsOutcome(
                    projectId,
                    period,
                    await engine.UpdateDocumentAsync(
                        Db,
                        UsageRequestsCol,
                        bucketId,
                        BuildObject(writer => writer.WriteNumber("requests_count", RequiredLong(bucket.Data, "requests_count") + delta)),
                        partial: true,
                        cancellationToken: cancellationToken)),
                DocumentNotFound => ToRequestsOutcome(
                    projectId,
                    period,
                    await engine.InsertDocumentAsync(
                        Db,
                        UsageRequestsCol,
                        BuildObject(writer =>
                        {
                            writer.WriteString("project_id", projectId);
                            writer.WriteString("period", period);
                            writer.WriteString("node_id", engine.NodeId);
                            writer.WriteNumber("requests_count", delta);
                        }),
                        bucketId,
                        cancellationToken)),
                CollectionNotFound nf => Failed(nf),
                EngineValidationFailure v => Failed(v),
                StorageFailure s => Failed(s),
            };
        }
        finally
        {
            _requestsGate.Release();
        }
    }

    public static string RequestsBucketId(string projectId, string period, string nodeId)
    {
        var node = Identifiers.IsValidDocumentId(nodeId) && nodeId.Length <= 64
            ? nodeId
            : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(nodeId)))[..32];
        return $"{projectId}_{period}_{node}";
    }

    private static RequestsIncrementOutcome ToRequestsOutcome(string projectId, string period, WriteDocumentOutcome write) =>
        write switch
        {
            StoredDocument doc => new MonthlyRequestsRecorded(projectId, period, RequiredLong(doc.Data, "requests_count")),
            UniqueConstraintFailure u => Failed(u),
            DocumentNotFound dnf => Failed(dnf),
            CollectionNotFound nf => Failed(nf),
            EngineValidationFailure v => Failed(v),
            ForeignKeyFailure fk => Failed(fk),
            StorageFailure s => Failed(s),
        };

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
