using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Infrastructure;

public readonly record struct NoReplay;

public readonly union ReplayOutcome(NoReplay, ReuseDetected, SystemStorageError);

public sealed partial class AuthLedger
{
    public async ValueTask<ReuseCheckOutcome> RecordAndCheckAsync(IReadOnlyList<Redemption> redemptions, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(redemptions);
        var committed = await engine.ExecuteTransactionAsync(SystemDb, new TransactionRequest([.. redemptions.Select(Redeem)]), cancellationToken);
        return committed switch
        {
            TransactionResponse => await CheckAllAsync(redemptions.Select(static redemption => redemption.TokenHash), cancellationToken),
            UniqueConstraintFailure u => await ReplayAsReuseAsync(redemptions, u.Detail, cancellationToken),
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            DocumentNotFound dnf => new SystemStorageError(dnf.Id),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<ReplayOutcome> ResolveReplayAsync(IReadOnlyList<Redemption> redemptions, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(redemptions);
        var ownIds = redemptions
            .Select(redemption => RedemptionId(redemption.Kind, redemption.TokenHash, NodeId))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var rows = await QueryAsync(IdIn(ownIds), ownIds.Length, cancellationToken);
        if (rows is SystemStorageError failure)
        {
            return failure;
        }

        var existing = rows is IReadOnlyList<StoredDocument> found
            ? found.Select(static row => row.Id).ToHashSet(StringComparer.Ordinal)
            : [];
        var replayed = redemptions
            .Where(redemption => existing.Contains(RedemptionId(redemption.Kind, redemption.TokenHash, NodeId)))
            .ToArray();
        if (replayed.Length == 0)
        {
            return new NoReplay();
        }

        var marked = await WriteAsync([.. replayed.Select(ReplayMarker)], cancellationToken);
        if (marked is { } markFailure)
        {
            return markFailure;
        }

        var resolved = await CheckAllAsync(replayed.Select(static redemption => redemption.TokenHash), cancellationToken);
        return resolved switch
        {
            ReuseDetected reuse => reuse,
            SingleRedemption => new ReuseDetected(replayed.Length, false),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<ReuseCheckOutcome> ReplayAsReuseAsync(IReadOnlyList<Redemption> redemptions, string detail, CancellationToken cancellationToken)
    {
        var replay = await ResolveReplayAsync(redemptions, cancellationToken);
        return replay switch
        {
            ReuseDetected reuse => reuse,
            NoReplay => new SystemStorageError(detail),
            SystemStorageError s => s,
        };
    }
}
