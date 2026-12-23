using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Transfers;

public sealed partial class TransferStore
{
    public async ValueTask<SystemStorageError?> BlockAsync(string emailHash, CancellationToken cancellationToken)
    {
        var inserted = await engine.InsertDocumentAsync(
            SystemStore.SystemDb,
            BlocksCollection,
            SystemDocuments.BuildJson(new Dictionary<string, object?>
            {
                ["email_hash"] = emailHash,
                ["created_at"] = Stamp(timeProvider.GetUtcNow()),
            }),
            cancellationToken: cancellationToken);
        return inserted switch
        {
            StoredDocument => null,
            UniqueConstraintFailure => null,
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            DocumentNotFound dnf => new SystemStorageError(dnf.Id),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<SystemStorageError?> UnblockAsync(string emailHash, CancellationToken cancellationToken)
    {
        var found = await engine.QueryAsync(
            SystemStore.SystemDb,
            BlocksCollection,
            new QueryRequest(Where: Eq("email_hash", emailHash), Select: ["id"], Limit: 10, IncludeTotal: false),
            cancellationToken);
        if (found is not QueryResponse rows)
        {
            return found switch
            {
                CollectionNotFound => null,
                EngineValidationFailure v => new SystemStorageError(v.Message),
                StorageFailure s => new SystemStorageError(s.Detail),
                QueryResponse => null,
            };
        }

        foreach (var row in rows.Items)
        {
            var removed = await engine.DeleteDocumentAsync(SystemStore.SystemDb, BlocksCollection, row.Id, cancellationToken);
            if (removed is StorageFailure s)
            {
                return new SystemStorageError(s.Detail);
            }
        }

        return null;
    }
}
