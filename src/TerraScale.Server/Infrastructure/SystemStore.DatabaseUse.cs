using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Infrastructure;

internal static class DatabaseUse
{
    public const string Unused = "unused";
    public const string Used = "used";
}

public sealed partial class SystemStore
{
    private const string UseField = "use_state";

    private const int UseAttempts = 5;

    private static readonly TimeSpan UseRetryDelay = TimeSpan.FromMilliseconds(200);

    internal static bool IsFirstWrite(CommittedOpBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        return batch.Entries.Count > 0
            && batch.Entries[0].Seq <= batch.Entries.Count
            && batch.Entries.Any(static entry => entry.Seq == 1);
    }

    internal async Task RecordFirstWriteAsync(string projectId, string databaseName, CancellationToken cancellationToken)
    {
        await Task.Yield();
        for (var attempt = 1; attempt <= UseAttempts; attempt++)
        {
            var settled = await GetDatabaseByNameAsync(projectId, databaseName, cancellationToken) switch
            {
                DatabaseInfo { Use: DatabaseUse.Used } => true,
                DatabaseInfo database => await RecordUsedAsync(database, cancellationToken),
                SystemNotFound => true,
                SystemStorageError => false,
            };
            if (settled)
            {
                return;
            }

            await Task.Delay(UseRetryDelay * attempt, timeProvider, cancellationToken);
        }
    }

    private async ValueTask<bool> RecordUsedAsync(DatabaseInfo database, CancellationToken cancellationToken)
    {
        var patch = BuildJson(new Dictionary<string, object?> { [UseField] = DatabaseUse.Used });
        return await engine.UpdateDocumentAsync(SystemDb, DatabasesCol, database.Id, patch, partial: true, cancellationToken) switch
        {
            StoredDocument or DocumentNotFound => true,
            CollectionNotFound or EngineValidationFailure or UniqueConstraintFailure or ForeignKeyFailure or StorageFailure => false,
        };
    }
}
