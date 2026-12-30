using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Infrastructure;

public sealed partial class SystemStore
{
    internal async ValueTask<DatabaseLookupOutcome> RecordConsistencyAsync(DatabaseInfo database, string consistency, long epoch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(database);
        using var lease = await _projectDatabaseGates.AcquireAsync(database.ProjectId, cancellationToken);
        var current = await engine.GetDocumentAsync(SystemDb, DatabasesCol, database.Id, cancellationToken: cancellationToken);
        if (current is not StoredDocument doc || !IsSameDatabase(doc, database))
        {
            return current is StorageFailure unread ? new SystemStorageError(unread.Detail) : new SystemNotFound($"Database '{database.Name}' not found.");
        }

        if (ToDatabaseInfo(doc) is var known && known.ConsistencyEpoch >= epoch)
        {
            return known;
        }

        var patch = BuildJson(new Dictionary<string, object?> { [ConsistencyField] = consistency, [ConsistencyEpochField] = epoch });
        return await engine.UpdateDocumentAsync(SystemDb, DatabasesCol, database.Id, patch, partial: true, cancellationToken) switch
        {
            StoredDocument updated => ToDatabaseInfo(updated),
            DocumentNotFound => new SystemNotFound($"Database '{database.Name}' not found."),
            CollectionNotFound missing => new SystemStorageError(missing.Name),
            EngineValidationFailure invalid => new SystemStorageError(invalid.Message),
            UniqueConstraintFailure unique => new SystemStorageError(unique.Detail),
            ForeignKeyFailure foreign => new SystemStorageError(foreign.Detail),
            StorageFailure failure => new SystemStorageError(failure.Detail),
        };
    }
}
