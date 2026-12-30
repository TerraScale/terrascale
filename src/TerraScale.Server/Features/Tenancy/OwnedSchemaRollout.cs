using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases.SchemaVersions;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Tenancy;

public sealed record OwnedSchemaRollout(string ProjectId, SchemaRolloutRequest Request);

public sealed class OwnedSchemaRolloutEndpoint(
    PeerAuth peerAuth,
    SchemaRolloutService rollouts,
    ReplicationCoordinator coordinator) : Endpoint<OwnedSchemaRollout, IResult>
{
    public override void Configure()
    {
        Post("/" + TenantAuthorityClient.OwnedRolloutPath);
        AuthenticateInHandler();
        Tags("Tenancy");
        Metadata(new ExcludeFromDescriptionAttribute());
        Accepts<OwnedSchemaRollout>("application/json");
        Produces<SchemaRolloutResult>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(OwnedSchemaRollout request, CancellationToken cancellationToken) =>
        peerAuth.Verify(HttpContext) switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerRefused refused => PeerAuth.RefusedResult(refused),
            PeerAuthorized => await ExecuteAsync(request, HttpContext.Request.Headers[PeerAuth.NodeHeaderName].ToString(), cancellationToken),
        };

    private async ValueTask<IResult> ExecuteAsync(OwnedSchemaRollout rollout, string node, CancellationToken cancellationToken)
    {
        if (rollout is not { ProjectId.Length: > 0, Request: { Preview: false, Databases.Count: > 0 and <= SchemaRolloutService.MaxBatch } })
        {
            return Results.BadRequest();
        }

        if (!await coordinator.PullSystemFromPeerAsync(node, cancellationToken))
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        return await rollouts.RunHereAsync(rollout.ProjectId, rollout.Request, cancellationToken) switch
        {
            SchemaRolloutResult result => Results.Json(result, ServerJson.Options),
            SchemaTemplateInvalid => Results.BadRequest(),
            SchemaTemplateMissing => Results.Conflict(),
            SchemaVersionStorageFailure => Results.StatusCode(StatusCodes.Status503ServiceUnavailable),
        };
    }
}
