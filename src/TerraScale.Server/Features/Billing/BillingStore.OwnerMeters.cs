using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Features.Billing;

public sealed partial class BillingStore
{
    private readonly union OwnerMeterOutcome(TransactionOperation, BillingStorageError);

    private async ValueTask<OwnerMeterOutcome> OwnerMeterAsync(string owner, string period, string bucketId, long added, string batch, CancellationToken ct)
    {
        var shared = await ReadMeterAsync(AccountMeterId(bucketId), ct);
        switch (shared)
        {
            case BillingStorageError failure:
                return failure;
            case BillingNotFound:
                return AccountMeter(owner, period, engine.NodeId, bucketId, added, batch);
            case StoredDocument doc when string.Equals(OptionalString(doc.Data, "user_id"), owner, StringComparison.Ordinal):
                return AccountMeter(owner, period, engine.NodeId, bucketId, RequiredLong(doc.Data, "quantity") + added, batch);
            case StoredDocument:
                break;
        }

        var ownBucket = bucketId + "|" + owner;
        return await ReadMeterAsync(AccountMeterId(ownBucket), ct) switch
        {
            BillingStorageError failure => failure,
            BillingNotFound => OwnerMeter(owner, period, bucketId, ownBucket, added, batch),
            StoredDocument doc => OwnerMeter(owner, period, bucketId, ownBucket, RequiredLong(doc.Data, "quantity") + added, batch),
        };
    }

    private TransactionOperation OwnerMeter(string owner, string period, string bucketId, string ownBucket, long total, string batch)
    {
        var meter = AccountMeter(owner, period, engine.NodeId, ownBucket, total, batch);
        return meter with { Id = AccountMeterId(ownBucket), Data = meter.Data };
    }
}
