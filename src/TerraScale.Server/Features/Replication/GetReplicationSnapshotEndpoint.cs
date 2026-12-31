using Microsoft.AspNetCore.Routing;
using System.Globalization;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Databases;

namespace TerraScale.Server.Features.Replication;

public sealed class GetReplicationSnapshotEndpoint(
    PeerAuth peerAuth,
    DocumentEngine engine,
    ReplicationCoordinator coordinator,
    ReplicationConfig config,
    ReplicationWireMetrics metrics,
    TimeProvider timeProvider) : EndpointWithoutRequest<IResult>
{
    public const string SnapshotSeqHeader = "X-TerraScale-Snapshot-Seq";
    public const string SnapshotHlcHeader = "X-TerraScale-Snapshot-Hlc";

    public override void Configure()
    {
        Get("/internal/replication/snapshot/{databaseKey}");
        AuthenticateInHandler();
        Tags("Replication");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces(StatusCodes.Status200OK);
        Produces<ReplicationError>(StatusCodes.Status401Unauthorized);
        Produces<ReplicationError>(StatusCodes.Status403Forbidden);
        Produces<ReplicationError>(StatusCodes.Status404NotFound);
        Produces<ReplicationError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var auth = peerAuth.Verify(HttpContext);
        return auth switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerRefused refused => PeerAuth.RefusedResult(refused),
            PeerAuthorized => await ExportAsync(cancellationToken),
        };
    }

    private async ValueTask<IResult> ExportAsync(CancellationToken cancellationToken)
    {
        var databaseKey = HttpContext.Request.RouteValues.TryGetValue("databaseKey", out var raw) && raw?.ToString() is { } text
            ? text
            : string.Empty;
        if (!ReplicationCoordinator.IsReplicableDatabaseKey(databaseKey))
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_database", "Database key is not replicable.");
        }

        if (!PlatformReplication.AdmitsRequester(HttpContext, databaseKey))
        {
            return PlatformReplication.MismatchResult(databaseKey, PlatformReplication.RequesterLayout(HttpContext));
        }

        var peerRegion = coordinator.ResolvePeerRegion(HttpContext.Request.Headers[PeerAuth.NodeHeaderName].ToString());
        if (peerRegion is not null && !await coordinator.IsRegionAllowedForPeerAsync(databaseKey, peerRegion, cancellationToken))
        {
            return PeerAuth.ErrorResult(StatusCodes.Status403Forbidden, DatabaseRegions.ExcludedCode, $"Database '{databaseKey}' is not replicated to region '{peerRegion}'.");
        }

        var readiness = await ColdOriginGuard.EnsureServableAsync(engine, coordinator, databaseKey, cancellationToken);
        switch (readiness)
        {
            case OriginMissing missingOrigin:
                return PeerAuth.ErrorResult(StatusCodes.Status404NotFound, "database_not_found", $"Database '{missingOrigin.DatabaseKey}' not found.");
            case OriginColdUnavailable cold:
                return ColdOriginGuard.ColdResult(HttpContext, cold);
            case OriginHot:
                break;
        }

        if (await RestoreEpochGuard.RefuseUnadoptedExportAsync(coordinator, databaseKey, cancellationToken) is { } unadopted)
        {
            return unadopted;
        }

        var destination = Path.Combine(config.TempDirectory, $"{databaseKey}.{Ulid.NewUlid(timeProvider.GetUtcNow())}.export");
        try
        {
            var exported = HttpContext.Request.Query["scope"] == "queues"
                ? await engine.ExportQueueSnapshotAsync(databaseKey, destination, cancellationToken)
                : await engine.ExportSnapshotAsync(databaseKey, destination, durable: false, cancellationToken);
            return exported switch
            {
                SnapshotExported snapshot => Stream(snapshot),
                SnapshotNotFound missing => Discard(destination, PeerAuth.ErrorResult(StatusCodes.Status404NotFound, "database_not_found", $"Database '{missing.DatabaseKey}' not found.")),
                StorageFailure failure => Discard(destination, PeerAuth.ErrorResult(StatusCodes.Status409Conflict, "database_unavailable", failure.Detail)),
            };
        }
        catch
        {
            PeerHttpClient.DiscardFile(destination);
            throw;
        }
    }

    private static IResult Discard(string path, IResult result)
    {
        PeerHttpClient.DiscardFile(path);
        return result;
    }

    private IResult Stream(SnapshotExported snapshot)
    {
        FileStream stream;
        try
        {
            stream = new FileStream(
                snapshot.FilePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read | FileShare.Delete,
                81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.DeleteOnClose);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Discard(snapshot.FilePath, PeerAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", ex.Message));
        }

        HttpContext.Response.Headers[SnapshotSeqHeader] = snapshot.LastSeq.ToString(CultureInfo.InvariantCulture);
        HttpContext.Response.Headers[SnapshotHlcHeader] = snapshot.MaxHlc.ToString(CultureInfo.InvariantCulture);
        var compress = ReplicationCompression.AcceptsZstd(HttpContext.Request.Headers.AcceptEncoding)
            && ReplicationCompression.ShouldCompress(snapshot.SizeBytes);
        return new ReplicationStreamResult(stream, snapshot.SizeBytes, compress, ReplicationWireKind.Snapshot, metrics);
    }
}
