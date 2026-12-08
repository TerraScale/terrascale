using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine;

public readonly record struct EngineValidationFailure(string Message);

public readonly record struct CollectionAlreadyExists(string Name);

public readonly record struct CollectionNotFound(string Name);

public readonly record struct DocumentNotFound(string Collection, string Id);

public readonly record struct UniqueConstraintFailure(string Detail);

public readonly record struct ForeignKeyFailure(string Detail);

public readonly record struct StorageFault;

public readonly record struct StorageTimedOut(TimeSpan Budget);

public readonly record struct StorageContended;

public readonly union StorageFailureKind(StorageFault, StorageTimedOut, StorageContended);

public readonly record struct StorageFailure(string Detail, StorageFailureKind Kind)
{
    public StorageFailure(string detail)
        : this(detail, new StorageFault())
    {
    }

    public static StorageFailure Busy(string detail) => new(detail, new StorageContended());

    internal static StorageFailure BeginFailed(Storage.SqliteBeginOutcome begun) => begun switch
    {
        Storage.SqliteBusy b => Busy(b.Detail),
        Storage.SqliteStorageFailure f => new(f.Detail),
        Microsoft.Data.Sqlite.SqliteTransaction => new("The write transaction opened while reporting a begin failure."),
    };

    public static StorageFailure TimedOut(TimeSpan budget) =>
        new($"The operation exceeded its {(long)budget.TotalMilliseconds} ms time budget and was stopped.", new StorageTimedOut(budget));
}

public readonly record struct DatabaseDeleted(string DatabaseKey);

public readonly record struct DatabaseBusy(string DatabaseKey, int ActiveReaders);

public readonly union DeleteDatabaseOutcome(DatabaseDeleted, DatabaseBusy, StorageFailure);

public readonly record struct CollectionDeleted(string Name);

public readonly record struct IndexDeleted(string Collection, string Name);

public readonly record struct DocumentDeleted(string Collection, string Id);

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
