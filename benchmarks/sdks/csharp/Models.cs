using TerraScale.Sdk;

namespace TerraScaleBench;

[TerraScaleCollection("cs_e2e_items")]
public sealed record Item(
    string Title,
    string Category,
    long Score,
    bool? Active = null,
    long? Views = null,
    string[]? Tags = null);

[TerraScaleDocument]
public sealed record ItemSummary(string Title, long Score);

public sealed class SdkCallFailed(string label, ApiFailure failure)
    : Exception($"{label}: {failure.StatusCode} {failure.Code} {failure.Message}")
{
    public ApiFailure Failure { get; } = failure;
}

public static class Items
{
    private static readonly string[] Words = ["alpha", "bravo", "charlie", "delta", "echo"];

    public static Item Of(int n, int categories, string? category = null) => new(
        $"Item {n} {Words[n % 5]} benchmark document",
        category ?? $"cat-{n % categories}",
        n % 100,
        n % 2 == 0,
        (n * 7) % 1000,
        [$"t{n % 5}", $"t{n % 3}"]);
}

public static class Ok
{
    public static TypedDocument<T> Doc<T>(InsertTypedDocumentOutcome<T> outcome, string label) => outcome switch
    {
        TypedDocument<T> doc => doc,
        ApiFailure failure => throw new SdkCallFailed(label, failure),
    };

    public static TypedDocument<T> Doc<T>(GetTypedDocumentOutcome<T> outcome, string label) => outcome switch
    {
        TypedDocument<T> doc => doc,
        ApiFailure failure => throw new SdkCallFailed(label, failure),
    };

    public static TypedDocument<T> Doc<T>(UpdateTypedDocumentOutcome<T> outcome, string label) => outcome switch
    {
        TypedDocument<T> doc => doc,
        ApiFailure failure => throw new SdkCallFailed(label, failure),
    };

    public static TypedDocument<T> Doc<T>(UpsertTypedDocumentOutcome<T> outcome, string label) => outcome switch
    {
        TypedDocument<T> doc => doc,
        ApiFailure failure => throw new SdkCallFailed(label, failure),
    };

    public static TypedQueryPage<T> Page<T>(QueryTypedDocumentsOutcome<T> outcome, string label) => outcome switch
    {
        TypedQueryPage<T> page => page,
        ApiFailure failure => throw new SdkCallFailed(label, failure),
    };

    public static TypedQueryPage<T> Page<T>(SearchTypedDocumentsOutcome<T> outcome, string label) => outcome switch
    {
        TypedQueryPage<T> page => page,
        ApiFailure failure => throw new SdkCallFailed(label, failure),
    };

    public static DeletedResponse Deleted(DeleteDocumentOutcome outcome, string label) => outcome switch
    {
        DeletedResponse deleted => deleted,
        ApiFailure failure => throw new SdkCallFailed(label, failure),
    };

    public static long Count(CountDocumentsOutcome outcome, string label) => outcome switch
    {
        long count => count,
        ApiFailure failure => throw new SdkCallFailed(label, failure),
    };

    public static TransactionResponse Committed(CommitTransactionOutcome outcome, string label) => outcome switch
    {
        TransactionResponse response => response,
        ApiFailure failure => throw new SdkCallFailed(label, failure),
    };

    public static CollectionDefinition Created(CreateCollectionOutcome outcome, string label) => outcome switch
    {
        CollectionDefinition definition => definition,
        ApiFailure failure => throw new SdkCallFailed(label, failure),
    };

    public static AggregateResponse Aggregated(AggregateDocumentsOutcome outcome, string label) => outcome switch
    {
        AggregateResponse response => response,
        ApiFailure failure => throw new SdkCallFailed(label, failure),
    };

    public static CollectionSubscription<T> Subscribed<T>(SubscribeTypedCollectionOutcome<T> outcome, string label) => outcome switch
    {
        CollectionSubscription<T> subscription => subscription,
        ApiFailure failure => throw new SdkCallFailed(label, failure),
    };

    public static string? FailureCode<T>(UpdateTypedDocumentOutcome<T> outcome) => outcome switch
    {
        TypedDocument<T> => null,
        ApiFailure failure => failure.Code,
    };

    public static string? FailureCode<T>(GetTypedDocumentOutcome<T> outcome) => outcome switch
    {
        TypedDocument<T> => null,
        ApiFailure failure => failure.Code,
    };

    public static string? FailureCode(CommitTransactionOutcome outcome) => outcome switch
    {
        TransactionResponse => null,
        ApiFailure failure => failure.Code,
    };

    public static string Describe(LiveMutationOutcome outcome) => outcome switch
    {
        MutationSettled settled => $"settled:{settled.Id}",
        MutationRejected rejected => $"rejected:{rejected.Failure.Code}",
        MutationTimedOut timedOut => $"timeout:{timedOut.Id}",
        MutationOutcomeUnknown unknown => $"unknown:{unknown.Failure.Code}",
    };

    public static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
