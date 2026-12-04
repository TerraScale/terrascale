using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Features.Billing;

public sealed partial class BillingStore
{
    private sealed record UsageDraft(
        string ProjectId,
        string Period,
        SubscriptionInfo Subscription,
        long Databases,
        long ApiKeys,
        long Buckets,
        string[] BucketIds,
        long Objects,
        long StorageBytes);

    public async ValueTask<ProjectUsageOutcome> GetProjectUsageAsync(
        string projectId,
        string ownerId,
        CancellationToken cancellationToken)
    {
        var subscription = await GetOrCreateSubscriptionAsync(ownerId, cancellationToken);
        return subscription switch
        {
            SubscriptionInfo info => await CountDatabasesAsync(NewUsageDraft(projectId, info), cancellationToken),
            BillingNotFound nf => new BillingStorageError(nf.Message),
            BillingStorageError s => s,
        };
    }

    private UsageDraft NewUsageDraft(string projectId, SubscriptionInfo subscription) =>
        new(
            projectId,
            timeProvider.GetUtcNow().ToString("yyyy-MM", CultureInfo.InvariantCulture),
            subscription,
            Databases: 0,
            ApiKeys: 0,
            Buckets: 0,
            BucketIds: [],
            Objects: 0,
            StorageBytes: 0);

    private async ValueTask<ProjectUsageOutcome> CountDatabasesAsync(UsageDraft draft, CancellationToken cancellationToken)
    {
        var res = await engine.QueryAsync(Db, DatabasesCol, new QueryRequest(Where: Eq("project_id", draft.ProjectId), Limit: 1), cancellationToken);
        return res switch
        {
            QueryResponse r => await CountApiKeysAsync(draft with { Databases = r.Total }, cancellationToken),
            CollectionNotFound nf => Failed(nf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private async ValueTask<ProjectUsageOutcome> CountApiKeysAsync(UsageDraft draft, CancellationToken cancellationToken)
    {
        var res = await engine.QueryAsync(Db, ApiKeysCol, new QueryRequest(Where: Eq("project_id", draft.ProjectId), Limit: 1), cancellationToken);
        return res switch
        {
            QueryResponse r => await CollectBucketsAsync(draft with { ApiKeys = r.Total }, cancellationToken),
            CollectionNotFound nf => Failed(nf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private async ValueTask<ProjectUsageOutcome> CollectBucketsAsync(UsageDraft draft, CancellationToken cancellationToken)
    {
        var res = await engine.QueryAsync(Db, BucketsCol, new QueryRequest(Where: Eq("project_id", draft.ProjectId), Limit: 1000), cancellationToken);
        return res switch
        {
            QueryResponse r => await SumObjectsAsync(
                draft with { Buckets = r.Total, BucketIds = [.. r.Items.Select(static bucket => bucket.Id)] },
                cancellationToken),
            CollectionNotFound nf => Failed(nf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private async ValueTask<ProjectUsageOutcome> SumObjectsAsync(UsageDraft draft, CancellationToken cancellationToken)
    {
        if (draft.BucketIds.Length == 0)
        {
            return await RecordUsageAsync(draft, cancellationToken);
        }
        var request = new AggregateRequest(
            Where: new FilterNode(FilterOperator.In, "bucket_id", StringArray(draft.BucketIds)),
            Metrics:
            [
                new AggregateMetric("object_count", AggregateFunction.Count),
                new AggregateMetric("total_bytes", AggregateFunction.Sum, "size_bytes"),
            ]);
        var res = await engine.AggregateAsync(Db, ObjectsCol, request, cancellationToken);
        return res switch
        {
            AggregateResponse r => await RecordUsageAsync(
                draft with { Objects = AggregateLong(r, "object_count"), StorageBytes = AggregateLong(r, "total_bytes") },
                cancellationToken),
            CollectionNotFound nf => Failed(nf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private async ValueTask<ProjectUsageOutcome> RecordUsageAsync(UsageDraft draft, CancellationToken cancellationToken)
    {
        var res = await FindUsageAsync(draft, cancellationToken);
        return res switch
        {
            QueryResponse r when r.Items.Count == 1 => await RefreshUsageAsync(draft, r.Items[0], cancellationToken),
            QueryResponse => await InsertUsageAsync(draft, cancellationToken),
            CollectionNotFound nf => Failed(nf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private ValueTask<QueryDocumentsOutcome> FindUsageAsync(UsageDraft draft, CancellationToken cancellationToken) =>
        engine.QueryAsync(
            Db,
            UsageCol,
            new QueryRequest(
                Where: new FilterNode(
                    FilterOperator.And,
                    Children: [Eq("project_id", draft.ProjectId), Eq("period", draft.Period)]),
                Limit: 1),
            cancellationToken);

    private async ValueTask<ProjectUsageOutcome> InsertUsageAsync(UsageDraft draft, CancellationToken cancellationToken)
    {
        var payload = BuildObject(writer =>
        {
            writer.WriteString("project_id", draft.ProjectId);
            writer.WriteString("period", draft.Period);
            writer.WriteNumber("requests_count", 0L);
            writer.WriteNumber("storage_bytes", draft.StorageBytes);
        });
        var inserted = await engine.InsertDocumentAsync(Db, UsageCol, payload, cancellationToken: cancellationToken);
        return inserted switch
        {
            StoredDocument doc => ToUsageResponse(draft, RequiredLong(doc.Data, "requests_count")),
            UniqueConstraintFailure => await RefreshConcurrentUsageAsync(draft, cancellationToken),
            CollectionNotFound nf => Failed(nf),
            DocumentNotFound dnf => Failed(dnf),
            EngineValidationFailure v => Failed(v),
            ForeignKeyFailure fk => Failed(fk),
            StorageFailure s => Failed(s),
        };
    }

    private async ValueTask<ProjectUsageOutcome> RefreshConcurrentUsageAsync(UsageDraft draft, CancellationToken cancellationToken)
    {
        var res = await FindUsageAsync(draft, cancellationToken);
        return res switch
        {
            QueryResponse r when r.Items.Count == 1 => await RefreshUsageAsync(draft, r.Items[0], cancellationToken),
            QueryResponse => new BillingStorageError($"Usage record for project '{draft.ProjectId}' period '{draft.Period}' vanished."),
            CollectionNotFound nf => Failed(nf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private async ValueTask<ProjectUsageOutcome> RefreshUsageAsync(UsageDraft draft, StoredDocument usage, CancellationToken cancellationToken)
    {
        var requests = RequiredLong(usage.Data, "requests_count");
        if (RequiredLong(usage.Data, "storage_bytes") == draft.StorageBytes)
        {
            return ToUsageResponse(draft, requests);
        }
        var payload = BuildObject(writer => writer.WriteNumber("storage_bytes", draft.StorageBytes));
        var updated = await engine.UpdateDocumentAsync(Db, UsageCol, usage.Id, payload, partial: true, cancellationToken: cancellationToken);
        return updated switch
        {
            StoredDocument doc => ToUsageResponse(draft, RequiredLong(doc.Data, "requests_count")),
            CollectionNotFound nf => Failed(nf),
            DocumentNotFound dnf => Failed(dnf),
            EngineValidationFailure v => Failed(v),
            UniqueConstraintFailure u => Failed(u),
            ForeignKeyFailure fk => Failed(fk),
            StorageFailure s => Failed(s),
        };
    }

    private static ProjectUsageResponse ToUsageResponse(UsageDraft draft, long monthlyRequests) =>
        new(
            draft.ProjectId,
            draft.Period,
            draft.Subscription.PlanSlug,
            ToInt(draft.Databases),
            ToInt(draft.Buckets),
            ToInt(draft.Objects),
            draft.StorageBytes,
            ToInt(draft.ApiKeys),
            monthlyRequests,
            draft.Subscription.Limits);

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
