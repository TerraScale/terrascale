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

    private readonly SingleFlightCache<QuotaCheckOutcome> _requestQuotaCache = new(timeProvider, RequestQuotaCacheTtl, MaxCachedQuotaEntries, IsCacheableQuota);
    private readonly SingleFlightCache<QuotaCheckOutcome> _storageQuotaCache = new(timeProvider, RequestQuotaCacheTtl, MaxCachedQuotaEntries, IsCacheableQuota);
    private readonly SingleFlightCache<ProjectOwnerOutcome> _projectOwnerCache = new(timeProvider, RequestQuotaCacheTtl, MaxCachedQuotaEntries, static outcome => outcome is ProjectOwner);

    public ValueTask<ProjectOwnerOutcome> ResolveProjectOwnerAsync(string projectId, CancellationToken cancellationToken) =>
        _projectOwnerCache.GetAsync(projectId, () => LoadProjectOwnerAsync(projectId), cancellationToken);

    public ValueTask<QuotaCheckOutcome> CheckMonthlyRequestQuotaAsync(
        string ownerId,
        string projectId,
        CancellationToken cancellationToken)
    {
        if (PlatformIdentity.IsPlatformProject(projectId))
        {
            return ValueTask.FromResult<QuotaCheckOutcome>(PlatformExempt(MonthlyRequestsResource));
        }

        return _requestQuotaCache.GetAsync(
            string.Concat(ownerId, "/", projectId),
            () => EvaluateMonthlyRequestsAsync(ownerId, projectId),
            cancellationToken);
    }

    public ValueTask<QuotaCheckOutcome> CheckStorageQuotaCachedAsync(string ownerId, CancellationToken cancellationToken) =>
        _storageQuotaCache.GetAsync(ownerId, () => CheckStorageQuotaAsync(ownerId, CancellationToken.None), cancellationToken);

    private static bool IsCacheableQuota(QuotaCheckOutcome outcome) =>
        outcome switch
        {
            QuotaAvailable => true,
            PlanLimitExceeded => true,
            BillingStorageError => false,
        };

    private async ValueTask<ProjectOwnerOutcome> LoadProjectOwnerAsync(string projectId)
    {
        var found = await engine.GetDocumentAsync(Db, ProjectsCol, projectId, cancellationToken: CancellationToken.None);
        return found switch
        {
            StoredDocument doc => new ProjectOwner(RequiredString(doc.Data, "owner_id")),
            DocumentNotFound => new BillingNotFound($"Project '{projectId}' not found."),
            EngineValidationFailure => new BillingNotFound($"Project '{projectId}' not found."),
            CollectionNotFound nf => Failed(nf),
            StorageFailure s => Failed(s),
        };
    }

    private async ValueTask<QuotaCheckOutcome> EvaluateMonthlyRequestsAsync(string ownerId, string projectId)
    {
        var plan = await ResolveEffectivePlanAsync(ownerId, CancellationToken.None);
        return plan switch
        {
            PlanInfo info => Evaluate(
                MonthlyRequestsResource,
                info,
                info.Limits.MaxMonthlyRequests,
                await SumProjectRequestsAsync(projectId, CurrentPeriod(), CancellationToken.None)),
            BillingNotFound nf => new BillingStorageError(nf.Message),
            BillingStorageError s => s,
        };
    }

    private string CurrentPeriod() =>
        timeProvider.GetUtcNow().ToString("yyyy-MM", CultureInfo.InvariantCulture);

    private async ValueTask<CountOutcome> SumProjectRequestsAsync(string projectId, string period, CancellationToken cancellationToken)
    {
        var filter = new FilterNode(FilterOperator.And, Children: [Eq("project_id", projectId), Eq("period", period)]);
        var nodes = await SumFieldAsync(UsageRequestsCol, filter, "requests_count", cancellationToken);
        var unfolded = await SumFieldAsync(LegacyUsageCol, filter, "requests_count", cancellationToken);
        return (nodes, unfolded) switch
        {
            (long counted, long legacy) => counted + legacy,
            (BillingStorageError s, _) => s,
            (_, BillingStorageError s) => s,
        };
    }

    public async ValueTask<RequestsIncrementOutcome> ApplyRequestBatchAsync(
        string projectId,
        string period,
        string batch,
        long delta,
        CancellationToken cancellationToken)
    {
        if (delta < 0 || batch.Length == 0)
        {
            return new RequestsRejected("Request batches must have an id and a non-negative count.");
        }

        var bucketId = RequestsBucketId(projectId, period, engine.NodeId);
        var found = await engine.GetDocumentAsync(Db, UsageRequestsCol, bucketId, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument bucket when string.Equals(OptionalString(bucket.Data, AppliedBatchField), batch, StringComparison.Ordinal) =>
                new MonthlyRequestsRecorded(projectId, period, RequiredLong(bucket.Data, "requests_count")),
            StoredDocument bucket => await ToRequestsOutcomeAsync(
                projectId,
                period,
                await engine.UpdateDocumentAsync(
                    Db,
                    UsageRequestsCol,
                    bucketId,
                    BuildObject(writer =>
                    {
                        writer.WriteNumber("requests_count", RequiredLong(bucket.Data, "requests_count") + delta);
                        writer.WriteString(AppliedBatchField, batch);
                    }),
                    partial: true,
                    cancellationToken: cancellationToken),
                cancellationToken),
            DocumentNotFound => await ToRequestsOutcomeAsync(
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
                        writer.WriteString(AppliedBatchField, batch);
                    }),
                    bucketId,
                    cancellationToken),
                cancellationToken),
            CollectionNotFound nf => Failed(nf),
            EngineValidationFailure v => new RequestsRejected(v.Message),
            StorageFailure s => Failed(s),
        };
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
