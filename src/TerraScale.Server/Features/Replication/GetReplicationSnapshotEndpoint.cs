using System.Globalization;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Features.Replication;

public sealed class GetReplicationSnapshotEndpoint(PeerAuth peerAuth, DocumentEngine engine, ReplicationConfig config) : EndpointWithoutRequest<IResult>
{
    public const string SnapshotSeqHeader = "X-TerraScale-Snapshot-Seq";
    public const string SnapshotHlcHeader = "X-TerraScale-Snapshot-Hlc";

    public override void Configure()
    {
        Get("/internal/replication/snapshot/{databaseKey}");
        AuthenticateInHandler();
        Tags("Replication");
        Produces(StatusCodes.Status200OK);
        Produces<ReplicationError>(StatusCodes.Status401Unauthorized);
        Produces<ReplicationError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var auth = peerAuth.Verify(HttpContext);
        return auth switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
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

        var destination = Path.Combine(config.TempDirectory, $"{databaseKey}.{Ulid.NewUlid()}.export");
        var exported = await engine.ExportSnapshotAsync(databaseKey, destination, cancellationToken);
        return exported switch
        {
            SnapshotExported snapshot => Stream(snapshot),
            SnapshotNotFound missing => PeerAuth.ErrorResult(StatusCodes.Status404NotFound, "database_not_found", $"Database '{missing.DatabaseKey}' not found."),
            StorageFailure failure => PeerAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", failure.Detail),
        };
    }

    private IResult Stream(SnapshotExported snapshot)
    {
        var stream = new FileStream(
            snapshot.FilePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read | FileShare.Delete,
            81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.DeleteOnClose);
        HttpContext.Response.Headers[SnapshotSeqHeader] = snapshot.LastSeq.ToString(CultureInfo.InvariantCulture);
        HttpContext.Response.Headers[SnapshotHlcHeader] = snapshot.MaxHlc.ToString(CultureInfo.InvariantCulture);
        return Results.File(stream, "application/octet-stream");
    }
}
