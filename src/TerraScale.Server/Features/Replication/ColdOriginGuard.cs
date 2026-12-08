using TerraScale.Engine;

namespace TerraScale.Server.Features.Replication;

public readonly record struct OriginHot(string DatabaseKey, bool Hydrated);

public readonly record struct OriginMissing(string DatabaseKey);

public readonly record struct OriginColdUnavailable(string DatabaseKey, string Reason);

public readonly union OriginReadiness(OriginHot, OriginMissing, OriginColdUnavailable);

public static class ColdOriginGuard
{
    public const string ColdErrorCode = "database_cold";

    public static async ValueTask<OriginReadiness> EnsureServableAsync(
        DocumentEngine engine,
        ReplicationCoordinator coordinator,
        string databaseKey,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(coordinator);
        if (coordinator.IsUnfinished(databaseKey))
        {
            return new OriginMissing(databaseKey);
        }

        if (engine.DatabaseExists(databaseKey))
        {
            return new OriginHot(databaseKey, false);
        }

        var cold = await coordinator.CheckLocalColdAsync(databaseKey, cancellationToken);
        return cold switch
        {
            LocalColdDatabase => await HydrateAsync(engine, databaseKey, cancellationToken),
            LocalNotCold => new OriginMissing(databaseKey),
            StorageFailure failure => new OriginColdUnavailable(databaseKey, failure.Detail),
        };
    }

    public static IResult ColdResult(HttpContext context, OriginColdUnavailable cold)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Response.Headers.RetryAfter = "2";
        return PeerAuth.ErrorResult(
            StatusCodes.Status409Conflict,
            ColdErrorCode,
            $"Database '{cold.DatabaseKey}' is cold on this node and could not be hydrated: {cold.Reason}");
    }

    private static async ValueTask<OriginReadiness> HydrateAsync(DocumentEngine engine, string databaseKey, CancellationToken cancellationToken)
    {
        var ensured = await engine.EnsureLocalAsync(databaseKey, cancellationToken);
        return ensured switch
        {
            DbAlreadyLocal => new OriginHot(databaseKey, false),
            DbHydrated => new OriginHot(databaseKey, true),
            DbNotInColdStore => new OriginColdUnavailable(databaseKey, "the cold snapshot is missing"),
            StorageFailure failure => new OriginColdUnavailable(databaseKey, failure.Detail),
        };
    }
}
