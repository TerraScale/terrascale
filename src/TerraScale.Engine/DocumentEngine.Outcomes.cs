using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine;

public readonly record struct InvalidRequest;

public readonly record struct ResponseBudgetExceeded(long MeasuredBytes, bool AtLeast, long LimitBytes);

public readonly record struct ExpressionOverflow;

public readonly union ValidationFailureKind(InvalidRequest, ResponseBudgetExceeded, ExpressionOverflow);

public readonly record struct EngineValidationFailure(string Message, ValidationFailureKind Kind)
{
    public EngineValidationFailure(string message)
        : this(message, new InvalidRequest())
    {
    }
}

public readonly record struct CollectionAlreadyExists(string Name);

public readonly record struct CollectionNotFound(string Name);

public readonly record struct DocumentNotFound(string Collection, string Id);

public readonly record struct UniqueConstraintFailure(string Detail);

public readonly record struct ForeignKeyFailure(string Detail);

public readonly record struct StorageFault;

public readonly record struct StorageTimedOut(TimeSpan Budget);

public readonly record struct StorageContended;

public readonly record struct StorageWriteTimedOut(TimeSpan Budget);

public readonly record struct StorageNodeRetiring;

public readonly record struct StorageTransactionTimedOut(TimeSpan Budget);

public readonly record struct StorageStrongUnavailable;

public readonly record struct StorageStrongUndecided;

public readonly union StorageFailureKind(StorageFault, StorageTimedOut, StorageContended, StorageWriteTimedOut, StorageNodeRetiring, StorageTransactionTimedOut, StorageStrongUnavailable, StorageStrongUndecided);

public readonly record struct StorageFailure(string Detail, StorageFailureKind Kind)
{
    public StorageFailure(string detail)
        : this(detail, Classify(detail, new StorageFault()))
    {
    }

    public static StorageFailure Busy(string detail) => new(detail, Classify(detail, new StorageContended()));

    public static StorageFailure Retiring => new(DocumentEngine.LocalWritesSealedDetail, new StorageNodeRetiring());

    private static StorageFailureKind Classify(string detail, StorageFailureKind otherwise) =>
        detail.Contains(DocumentEngine.LocalWritesSealedDetail, StringComparison.Ordinal) ? new StorageNodeRetiring()
        : string.Equals(detail, DocumentEngine.StrongUnavailableDetail, StringComparison.Ordinal) ? new StorageStrongUnavailable()
        : string.Equals(detail, DocumentEngine.StrongUndecidedDetail, StringComparison.Ordinal) ? new StorageStrongUndecided()
        : otherwise;

    public static StorageFailure TimedOut(TimeSpan budget) =>
        new($"The operation exceeded its {(long)budget.TotalMilliseconds} ms time budget and was stopped.", new StorageTimedOut(budget));

    public static StorageFailure WriteTimedOut(TimeSpan budget) =>
        new($"The write exceeded its {(long)budget.TotalMilliseconds} ms time budget and was rolled back.", new StorageWriteTimedOut(budget));

    public static StorageFailure TransactionTimedOut(TimeSpan budget) =>
        new($"The transaction exceeded its {(long)budget.TotalMilliseconds} ms writer budget and was rolled back.", new StorageTransactionTimedOut(budget));
}

public readonly record struct DatabaseDeleted(string DatabaseKey);

public readonly record struct DatabaseBusy(string DatabaseKey, int ActiveReaders);

public readonly union DeleteDatabaseOutcome(DatabaseDeleted, DatabaseBusy, StorageFailure);

public readonly record struct CollectionDeleted(string Name);

public readonly record struct IndexDeleted(string Collection, string Name);

public readonly record struct DocumentDeleted(string Collection, string Id)
{
    internal IReadOnlyDictionary<string, string>? Refs { get; init; }
}

public readonly union ListCollectionsOutcome(
    IReadOnlyList<CollectionDefinition>,
    StorageFailure);

public readonly union GetCollectionOutcome(
    CollectionDefinition,
    CollectionNotFound,
    StorageFailure);

public readonly union CreateCollectionOutcome(
    CollectionDefinition,
    CollectionAlreadyExists,
    EngineValidationFailure,
    StorageFailure);

public sealed record CollectionsCreated(IReadOnlyList<CollectionDefinition> Created, IReadOnlyList<CollectionDefinition> Existing);

public readonly union CreateCollectionsOutcome(
    CollectionsCreated,
    CollectionAlreadyExists,
    EngineValidationFailure,
    StorageFailure);

public readonly union AlterCollectionOutcome(
    CollectionDefinition,
    CollectionNotFound,
    EngineValidationFailure,
    UniqueConstraintFailure,
    ForeignKeyFailure,
    StorageFailure);

public readonly union DropCollectionOutcome(
    CollectionDeleted,
    CollectionNotFound,
    ForeignKeyFailure,
    StorageFailure);

public readonly record struct IndexNotFound(string Collection, string Name);

public readonly union DropIndexOutcome(
    IndexDeleted,
    CollectionNotFound,
    IndexNotFound,
    EngineValidationFailure,
    StorageFailure);

public sealed record IndexInfo(string Name, IReadOnlyList<string> Fields, bool Unique, bool Implicit);

public readonly union ListIndexesOutcome(
    IReadOnlyList<IndexInfo>,
    CollectionNotFound,
    StorageFailure);

public readonly union GetDocumentOutcome(
    StoredDocument,
    CollectionNotFound,
    DocumentNotFound,
    EngineValidationFailure,
    StorageFailure);

public readonly union WriteDocumentOutcome(
    StoredDocument,
    CollectionNotFound,
    DocumentNotFound,
    EngineValidationFailure,
    UniqueConstraintFailure,
    ForeignKeyFailure,
    StorageFailure);

public readonly union DeleteDocumentOutcome(
    DocumentDeleted,
    CollectionNotFound,
    DocumentNotFound,
    ForeignKeyFailure,
    StorageFailure);

public readonly union QueryDocumentsOutcome(
    QueryResponse,
    CollectionNotFound,
    EngineValidationFailure,
    StorageFailure);

public readonly union CountDocumentsOutcome(
    long,
    CollectionNotFound,
    EngineValidationFailure,
    StorageFailure);

public readonly union AggregateDocumentsOutcome(
    AggregateResponse,
    CollectionNotFound,
    EngineValidationFailure,
    StorageFailure);

public readonly union TransactionOutcome(
    TransactionResponse,
    CollectionNotFound,
    DocumentNotFound,
    EngineValidationFailure,
    UniqueConstraintFailure,
    ForeignKeyFailure,
    StorageFailure);
