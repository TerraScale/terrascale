using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Functions.Runtime;
using TerraScale.Server.Features.Functions.Api;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Functions.Host;

public sealed record FunctionQueueSendRequest(string ProjectId, string Database, string Queue, QueueSend Message);

public sealed record FunctionQueueSendResponse(string? Id, bool Duplicate, int Status = 200, string? Error = null);

public sealed record FunctionTxRead(string Collection, string Id, string? Version);

public sealed record FunctionTxQuery(string Collection, QueryRequest Query, string Fingerprint);

public sealed record FunctionQueueTxRequest(
    string ProjectId,
    string OwnerId,
    string Database,
    IReadOnlyList<FunctionTxRead> Reads,
    IReadOnlyList<FunctionTxQuery> Queries,
    IReadOnlyList<HostWrite> Writes,
    long Bytes);

public sealed record FunctionQueueTxResponse(byte[] ResultJson);

public static class FunctionQueuePeerEndpoint
{
    public const string SendPath = "internal/functions/queue-send";
    public const string TxPath = "internal/functions/queue-tx";
}

public sealed class FunctionQueueSendPeerEndpoint(PeerAuth peerAuth, HostServices services) : Endpoint<FunctionQueueSendRequest, IResult>
{
    public override void Configure()
    {
        Post("/" + FunctionQueuePeerEndpoint.SendPath);
        AuthenticateInHandler();
        Tags("Functions");
        Metadata(new ExcludeFromDescriptionAttribute(), FunctionsRoute.Instance);
        Produces<FunctionQueueSendResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(FunctionQueueSendRequest req, CancellationToken cancellationToken) =>
        peerAuth.Verify(HttpContext) switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerRefused refused => PeerAuth.RefusedResult(refused),
            PeerAuthorized => await ServeAsync(req, cancellationToken),
        };

    private async ValueTask<IResult> ServeAsync(FunctionQueueSendRequest? req, CancellationToken cancellationToken)
    {
        if (req is null || !Identifiers.IsValidName(req.Database) || !QueueNames.IsValid(req.Queue) || req.Message is null)
        {
            return Results.Json(new FunctionQueueSendResponse(null, false, 400, "Invalid queue send request."), ServerJson.Options);
        }

        var found = await services.CatchUp.FindDatabaseAsync(req.ProjectId, req.Database, cancellationToken);
        if (found is not DatabaseInfo database)
        {
            return Results.Json(new FunctionQueueSendResponse(null, false, 503, "Database not found on queue owner."), ServerJson.Options);
        }

        var engineKey = SystemStore.ResolveEngineKey(database.ProjectId, database.Name);
        using var scope = services.QueueAuthority.EnterScope(database.ProjectId, database.Id);
        var outcome = await services.Queues.ExecuteAsync(engineKey, new SendQueueCommand(req.Queue, [req.Message]), 0, cancellationToken);
        return outcome switch
        {
            QueueSent sent when sent.Messages.Count > 0 => Results.Json(new FunctionQueueSendResponse(sent.Messages[0].Id, sent.Messages[0].Duplicate), ServerJson.Options),
            QueueFailure failure => Results.Json(new FunctionQueueSendResponse(null, false, failure.Status, failure.Message), ServerJson.Options),
            StorageFailure => Results.Json(new FunctionQueueSendResponse(null, false, 503, "Queue storage unavailable."), ServerJson.Options),
            _ => Results.Json(new FunctionQueueSendResponse(null, false, 503, "Queue did not return a receipt."), ServerJson.Options),
        };
    }
}

public sealed class FunctionQueueTxPeerEndpoint(PeerAuth peerAuth, HostServices services) : Endpoint<FunctionQueueTxRequest, IResult>
{
    public override void Configure()
    {
        Post("/" + FunctionQueuePeerEndpoint.TxPath);
        AuthenticateInHandler();
        Tags("Functions");
        Metadata(new ExcludeFromDescriptionAttribute(), FunctionsRoute.Instance);
        Produces<FunctionQueueTxResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(FunctionQueueTxRequest req, CancellationToken cancellationToken) =>
        peerAuth.Verify(HttpContext) switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerRefused refused => PeerAuth.RefusedResult(refused),
            PeerAuthorized => await ServeAsync(req, cancellationToken),
        };

    private async ValueTask<IResult> ServeAsync(FunctionQueueTxRequest? req, CancellationToken cancellationToken)
    {
        if (req is null || !Identifiers.IsValidName(req.Database) || req.Writes is null || req.Writes.Count == 0 || req.Writes.Count > HostTransaction.MaxWrites)
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", "Invalid transaction request.");
        }

        var found = await services.CatchUp.FindDatabaseAsync(req.ProjectId, req.Database, cancellationToken);
        if (found is not DatabaseInfo database)
        {
            return PeerAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "queue_owner_unavailable", "Database not found on queue owner.");
        }

        var engineKey = SystemStore.ResolveEngineKey(database.ProjectId, database.Name);
        var tx = new HostTransaction("remote", new ResolvedDatabase(database.Name, database.Name, engineKey, database));
        foreach (var read in req.Reads)
        {
            tx.Reads[(read.Collection, read.Id)] = read.Version;
        }

        foreach (var query in req.Queries)
        {
            tx.Queries.Add((query.Collection, query.Query, query.Fingerprint));
        }

        tx.Writes.AddRange(req.Writes);
        tx.Bytes = req.Bytes;
        HostCallResult result;
        using (services.QueueAuthority.EnterScope(database.ProjectId, database.Id))
        using (var op = services.QueueAuthority.EnterOperation())
        {
            result = op.Allowed
                ? await FunctionHost.ExecuteCommitLocalAsync(services, tx, req.OwnerId, req.ProjectId, cancellationToken)
                : HostAnswers.Unavailable("The database queue owner is unavailable. Retry shortly.");
        }

        var bytes = result switch
        {
            HostCallAnswer answer => answer.Json.ToArray(),
            HostCallRefused refused => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { kind = refused.Kind, message = refused.Message }, ServerJson.Options),
        };
        return Results.Json(new FunctionQueueTxResponse(bytes), ServerJson.Options);
    }
}
