using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Functions.Api;

public sealed record IdempotencyPeerRequest(string Op, IdempotencyRecordInfo Record);

public sealed record IdempotencyPeerResponse(bool Done, IdempotencyRecordInfo? Found = null);

public sealed class FunctionIdempotencyPeerEndpoint(PeerAuth peerAuth, FunctionIdempotency idempotency) : Endpoint<IdempotencyPeerRequest, IResult>
{
    public override void Configure()
    {
        Post("/" + FunctionIdempotency.PeerPath);
        AuthenticateInHandler();
        Tags("Functions");
        Metadata(new ExcludeFromDescriptionAttribute(), FunctionsRoute.Instance);
        Produces<IdempotencyPeerResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(IdempotencyPeerRequest req, CancellationToken cancellationToken) =>
        peerAuth.Verify(HttpContext) switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerRefused refused => PeerAuth.RefusedResult(refused),
            PeerAuthorized => await ServeAsync(req, cancellationToken),
        };

    private async ValueTask<IResult> ServeAsync(IdempotencyPeerRequest? request, CancellationToken cancellationToken)
    {
        if (request is not { Op: "claim" or "save" or "abandon" or "running", Record: { ProjectId: not null, Key: not null } record }
            || !Identifiers.IsValidDocumentId(FunctionStore.Id(record.ProjectId, record.Key)))
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", "A known operation and a record are required.");
        }

        return await idempotency.ServeAsync(request.Op, record, cancellationToken) is { } answer
            ? Results.Json(answer, ServerJson.Options)
            : PeerAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "functions_unavailable", "The record could not be read or written right now.");
    }
}
