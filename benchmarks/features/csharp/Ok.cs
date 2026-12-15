using System.Globalization;
using System.Text.Json;
using TerraScale.Sdk;

namespace TerraScaleFeatureBench;

public static class Ok
{
    public static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new BenchFailure($"assertion failed: {message}");
        }
    }

    public static BenchFailure Fail(string label, ApiFailure failure) =>
        new($"{label}: {failure.Code} ({failure.StatusCode?.ToString(CultureInfo.InvariantCulture) ?? "n/a"}): {failure.Message}");

    public static void CollectionOrExists(CreateCollectionOutcome outcome, string label)
    {
        switch (outcome)
        {
            case CollectionDefinition:
                return;
            case ApiFailure { Code: ApiErrorCodes.CollectionExists }:
                return;
            case ApiFailure failure:
                throw Fail(label, failure);
        }
    }

    public static void BucketOrExists(CreateBucketOutcome outcome, string label)
    {
        switch (outcome)
        {
            case BucketInfo:
                return;
            case ApiFailure { Code: "bucket_exists" }:
                return;
            case ApiFailure failure:
                throw Fail(label, failure);
        }
    }

    public static CollectionDefinition AddField(AddFieldOutcome outcome, string label) => outcome switch
    {
        CollectionDefinition definition => definition,
        ApiFailure failure => throw Fail(label, failure),
    };

    public static CollectionDefinition CreateIndex(CreateIndexOutcome outcome, string label) => outcome switch
    {
        CollectionDefinition definition => definition,
        ApiFailure failure => throw Fail(label, failure),
    };

    public static TypedDocument<T> Doc<T>(InsertTypedDocumentOutcome<T> outcome, string label) => outcome switch
    {
        TypedDocument<T> doc => doc,
        ApiFailure failure => throw Fail(label, failure),
    };

    public static TypedDocument<T> Doc<T>(GetTypedDocumentOutcome<T> outcome, string label) => outcome switch
    {
        TypedDocument<T> doc => doc,
        ApiFailure failure => throw Fail(label, failure),
    };

    public static TypedDocument<T>? DocOrMissing<T>(GetTypedDocumentOutcome<T> outcome, string label) => outcome switch
    {
        TypedDocument<T> doc => doc,
        ApiFailure { StatusCode: 404 } => null,
        ApiFailure failure => throw Fail(label, failure),
    };

    public static TypedDocument<T> Doc<T>(UpdateTypedDocumentOutcome<T> outcome, string label) => outcome switch
    {
        TypedDocument<T> doc => doc,
        ApiFailure failure => throw Fail(label, failure),
    };

    public static TypedDocument<T> Doc<T>(UpsertTypedDocumentOutcome<T> outcome, string label) => outcome switch
    {
        TypedDocument<T> doc => doc,
        ApiFailure failure => throw Fail(label, failure),
    };

    public static TypedDocument<T>? ConflictOrDoc<T>(UpdateTypedDocumentOutcome<T> outcome, string label) => outcome switch
    {
        TypedDocument<T> doc => doc,
        ApiFailure { Code: ApiErrorCodes.PreconditionFailed } => null,
        ApiFailure failure => throw Fail(label, failure),
    };

    public static ApiFailure ExpectErrorCode<T>(InsertTypedDocumentOutcome<T> outcome, string code, string label) => outcome switch
    {
        TypedDocument<T> doc => throw new BenchFailure($"{label}: expected {code} but insert succeeded ({doc.Id})"),
        ApiFailure failure when failure.Code == code => failure,
        ApiFailure failure => throw Fail($"{label}: expected {code}", failure),
    };

    public static DeletedResponse Deleted(DeleteDocumentOutcome outcome, string label) => outcome switch
    {
        DeletedResponse deleted => deleted,
        ApiFailure failure => throw Fail(label, failure),
    };

    public static BulkInsertResponse BulkInsert(BulkInsertOutcome outcome, string label) => outcome switch
    {
        BulkInsertResponse response => response,
        ApiFailure failure => throw Fail(label, failure),
    };

    public static TypedBulkInsertResponse<T> BulkInsertTyped<T>(BulkInsertTypedDocumentsOutcome<T> outcome, string label) => outcome switch
    {
        TypedBulkInsertResponse<T> response => response,
        ApiFailure failure => throw Fail(label, failure),
    };

    public static BulkWriteResponse BulkWrite(BulkWriteOutcome outcome, string label) => outcome switch
    {
        BulkWriteResponse response => response,
        ApiFailure failure => throw Fail(label, failure),
    };

    public static DownloadedExport Export(ExportCollectionOutcome outcome, string label) => outcome switch
    {
        DownloadedExport export => export,
        ApiFailure failure => throw Fail(label, failure),
    };

    public static TypedQueryPage<T> Page<T>(QueryTypedDocumentsOutcome<T> outcome, string label) => outcome switch
    {
        TypedQueryPage<T> page => page,
        ApiFailure failure => throw Fail(label, failure),
    };

    public static TypedQueryPage<T> Search<T>(SearchTypedDocumentsOutcome<T> outcome, string label) => outcome switch
    {
        TypedQueryPage<T> page => page,
        ApiFailure failure => throw Fail(label, failure),
    };

    public static AggregateResponse Aggregate(AggregateDocumentsOutcome outcome, string label) => outcome switch
    {
        AggregateResponse response => response,
        ApiFailure failure => throw Fail(label, failure),
    };

    public static long Count(CountDocumentsOutcome outcome, string label) => outcome switch
    {
        long count => count,
        ApiFailure failure => throw Fail(label, failure),
    };

    public static TransactionResponse Transaction(CommitTransactionOutcome outcome, string label) => outcome switch
    {
        TransactionResponse response => response,
        ApiFailure failure => throw Fail(label, failure),
    };

    public static MutationSettled LiveMut(LiveMutationOutcome outcome, string label) => outcome switch
    {
        MutationSettled settled => settled,
        MutationRejected rejected => throw Fail(label, rejected.Failure),
        MutationTimedOut timedOut => throw new BenchFailure($"{label}: timed out ({timedOut.Id})"),
        MutationOutcomeUnknown unknown => throw new BenchFailure($"{label}: unknown outcome ({unknown.Id})"),
    };

    public static long LiveAgg(LiveAggregateResult result, string alias)
    {
        Check(result.Error is null, $"live aggregate error {result.Error?.Code}: {result.Error?.Message}");
        long total = 0;
        foreach (var row in result.Rows)
        {
            if (row.TryGetValue(alias, out var value) && value.ValueKind == JsonValueKind.Number)
            {
                total += value.TryGetInt64(out var whole) ? whole : (long)value.GetDouble();
            }
        }
        return total;
    }

    public static bool LiveSearch<T>(LiveResult<T> result, string id)
    {
        Check(result.Error is null, $"live search error {result.Error?.Code}: {result.Error?.Message}");
        return result.ById.ContainsKey(id);
    }

    public static CollectionSubscription<T> Sub<T>(SubscribeTypedCollectionOutcome<T> outcome, string label) => outcome switch
    {
        CollectionSubscription<T> sub => sub,
        ApiFailure failure => throw Fail(label, failure),
    };

    public static string SubEnd(SubscriptionEnd? end) => end switch
    {
        SubscriptionClosed closed => $"closed ({closed.Reason})",
        ApiFailure failure => $"failed {failure.Code}: {failure.Message}",
        null => "open",
    };

    public static BackupInfo Backup(CreateBackupOutcome outcome, string label) => outcome switch
    {
        BackupInfo info => info,
        ApiFailure failure => throw Fail(label, failure),
    };

    public static IReadOnlyList<BackupInfo> Backups(GetBackupListOutcome outcome, string label) => outcome switch
    {
        BackupList list => list.Items,
        ApiFailure failure => throw Fail(label, failure),
    };

    public static DownloadedBackup BackupDownload(DownloadBackupOutcome outcome, string label) => outcome switch
    {
        DownloadedBackup dl => dl,
        ApiFailure failure => throw Fail(label, failure),
    };

    public static RestoreBackupResponse BackupRestore(RestoreBackupOutcome outcome, string label) => outcome switch
    {
        RestoreBackupResponse response => response,
        ApiFailure failure => throw Fail(label, failure),
    };

    public static EvictDatabaseResponse? EvictOrConflict(EvictDatabaseOutcome outcome, string label) => outcome switch
    {
        EvictDatabaseResponse response => response,
        ApiFailure { Code: "eviction_conflict" } => null,
        ApiFailure failure => throw Fail(label, failure),
    };

    public static HydrateDatabaseResponse Hydrate(HydrateDatabaseOutcome outcome, string label) => outcome switch
    {
        HydrateDatabaseResponse response => response,
        ApiFailure failure => throw Fail(label, failure),
    };

    public static DatabaseStorageStatus Storage(GetDatabaseStorageOutcome outcome, string label) => outcome switch
    {
        DatabaseStorageStatus status => status,
        ApiFailure failure => throw Fail(label, failure),
    };

    public static ObjectInfo Upload(UploadObjectOutcome outcome, string label) => outcome switch
    {
        ObjectInfo info => info,
        ApiFailure failure => throw Fail(label, failure),
    };

    public static DownloadedObject Download(DownloadObjectOutcome outcome, string label) => outcome switch
    {
        DownloadedObject dl => dl,
        ApiFailure failure => throw Fail(label, failure),
    };

    public static ObjectHead Head(HeadObjectOutcome outcome, string label) => outcome switch
    {
        ObjectHead head => head,
        ApiFailure failure => throw Fail(label, failure),
    };

    public static CreatedWebhookResponse Webhook(CreateWebhookOutcome outcome, string label) => outcome switch
    {
        CreatedWebhookResponse created => created,
        ApiFailure failure => throw Fail(label, failure),
    };

    public static string WebhookDeleted(DeleteWebhookOutcome outcome) => outcome switch
    {
        WebhookDeletedResponse => "deleted",
        ApiFailure failure => $"delete failed: {failure.Code}",
    };

    public static AuthResponse Login(LoginOutcome outcome, string label) => outcome switch
    {
        AuthResponse auth => auth,
        MfaChallengeRequired => throw new BenchFailure($"{label}: unexpected MFA challenge"),
        ApiFailure failure => throw Fail(label, failure),
    };

    public static DiscoveryResponse Discovery(GetDiscoveryOutcome outcome, string label) => outcome switch
    {
        DiscoveryResponse disc => disc,
        ApiFailure failure => throw Fail(label, failure),
    };

    public static ProjectAnalytics Analytics(GetAnalyticsOutcome outcome, string label) => outcome switch
    {
        ProjectAnalytics analytics => analytics,
        ApiFailure failure => throw Fail(label, failure),
    };

    public static bool WebhookVerified(WebhookSignatureOutcome outcome) => outcome switch
    {
        WebhookSignatureVerified => true,
        WebhookSignatureRejected => false,
    };

    public static string WebhookRejection(WebhookSignatureOutcome outcome) => outcome switch
    {
        WebhookSignatureVerified => string.Empty,
        WebhookSignatureRejected rejected => rejected.Reason,
    };
}
