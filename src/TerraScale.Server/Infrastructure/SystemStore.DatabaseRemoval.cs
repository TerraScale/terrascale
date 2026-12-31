using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Backups;
using TerraScale.Server.Features.DashboardPreferences;
using TerraScale.Server.Features.Projects;
using TerraScale.Server.Features.Projects.Audit;

namespace TerraScale.Server.Infrastructure;

public sealed partial class SystemStore
{
    public async ValueTask<DatabaseDeleteOutcome> DeleteDatabaseCheckedAsync(string projectId, string name, CancellationToken cancellationToken, JsonElement? auditEntry = null)
    {
        if (PlatformIdentity.IsProtectedDatabase(projectId, name))
        {
            return new SystemConflict($"The internal {name} database cannot be deleted.");
        }

        var lookup = await GetDatabaseByNameSlowAsync(projectId, name, cancellationToken);
        return lookup switch
        {
            DatabaseInfo info when ProjectDashboard.Managed(info) => new SystemConflict("Project views are managed by the console."),
            DatabaseInfo info => await RemoveDatabaseAsync(projectId, info, cancellationToken, auditEntry),
            SystemNotFound nf => nf,
            SystemStorageError s => s,
        };
    }

    private async ValueTask<DatabaseDeleteOutcome> RemoveDatabaseAsync(string projectId, DatabaseInfo info, CancellationToken cancellationToken, JsonElement? auditEntry = null)
    {
        var key = ProjectDbKey(projectId, info.Name);
        using var lease = await AcquireDatabaseLifecycleGateAsync(projectId, info.Name, cancellationToken);
        List<TransactionOperation> records = [new(TransactionOpKind.Delete, DatabasesCol, info.Id)];
        switch (await engine.GetDocumentAsync(SystemDb, BackupStore.RestoreEpochsCollection, key, cancellationToken: cancellationToken))
        {
            case StoredDocument:
                records.Add(new TransactionOperation(TransactionOpKind.Delete, BackupStore.RestoreEpochsCollection, key));
                break;
            case StorageFailure unread:
                return new SystemStorageError(unread.Detail);
            case DocumentNotFound or CollectionNotFound or EngineValidationFailure:
                break;
        }

        if (auditEntry is { } entry)
        {
            records.Add(new TransactionOperation(TransactionOpKind.Create, AuditStore.Collection, null, entry));
        }

        var retired = await engine.RetireDatabaseAsync(key, info.Id, records, cancellationToken);
        return retired switch
        {
            DatabaseDeleted => AnnounceDatabaseRemoval(info),
            DocumentNotFound { Collection: DatabasesCol } => new SystemNotFound($"Database '{info.Name}' not found."),
            DocumentNotFound missing => new SystemStorageError($"Record '{missing.Id}' of database '{info.Name}' changed during the delete; nothing was deleted."),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            StorageFailure { Kind: StorageContended } => new SystemBusy($"Database '{info.Name}' could not be deleted right now; retry shortly."),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    internal async ValueTask<bool> DiscardLeftoverAsync(string projectId, string name, CancellationToken cancellationToken)
    {
        using var lease = await AcquireDatabaseLifecycleGateAsync(projectId, name, cancellationToken);
        var key = ProjectDbKey(projectId, name);
        return await GetDatabaseByNameSlowAsync(projectId, name, cancellationToken) is SystemNotFound
            && (!engine.DatabaseExists(key) || await engine.DiscardLocalCopyAsync(key, static () => true, cancellationToken) is LocalCopyDiscarded)
            && await engine.ResolveDiscardedDeleteAsync(key, cancellationToken) is null;
    }

    private DatabaseDeleteOutcome AnnounceDatabaseRemoval(DatabaseInfo info)
    {
        if (!EdgeCacheRules.NeverCached(info))
        {
            purgeQueue.EnqueueDatabase(info.ProjectId, info.Name);
        }

        events.Publish(new DatabaseDeletedEvent(info.ProjectId, info.Name, timeProvider.GetUtcNow(), !DatabaseReadiness.IsReady(info)));
        return true;
    }
}
