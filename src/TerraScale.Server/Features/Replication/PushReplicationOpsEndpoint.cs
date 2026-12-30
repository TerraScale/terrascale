using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Engine;

namespace TerraScale.Server.Features.Replication;

public sealed class PushReplicationOpsEndpoint(
    PeerAuth peerAuth,
    ReplicationCoordinator coordinator,
    DocumentEngine engine,
    ReplicationConfig config,
    ReplicationWireMetrics metrics,
    TimeProvider timeProvider,
    ILogger<PushReplicationOpsEndpoint> logger) : EndpointWithoutRequest<IResult>
{
    public const string NotHeldCode = "not_held";

    public override void Configure()
    {
        Post("/internal/replication/push");
        AuthenticateInHandler();
        Tags("Replication");
        Metadata(new ExcludeFromDescriptionAttribute());
        Accepts<ReplicationPushRequest>("application/json");
        Produces<ReplicationPushResponse>(StatusCodes.Status200OK);
        Produces<ReplicationError>(StatusCodes.Status400BadRequest);
        Produces<ReplicationError>(StatusCodes.Status401Unauthorized);
        Produces<ReplicationError>(StatusCodes.Status403Forbidden);
        Produces<ReplicationError>(StatusCodes.Status409Conflict);
        Produces<ReplicationError>(StatusCodes.Status413PayloadTooLarge);
        Produces<ReplicationError>(StatusCodes.Status415UnsupportedMediaType);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var auth = peerAuth.Verify(HttpContext);
        return auth switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerRefused refused => PeerAuth.RefusedResult(refused),
            PeerAuthorized => await ReadAndApplyAsync(cancellationToken),
        };
    }

    private async ValueTask<IResult> ReadAndApplyAsync(CancellationToken cancellationToken)
    {
        var body = await ReplicationCompression.ReadPushRequestAsync(
            HttpContext.Request,
            metrics,
            config.IdleReadTimeout,
            timeProvider,
            cancellationToken);
        return body switch
        {
            ReplicationPushRequest request => await ApplyAsync(request, cancellationToken),
            ReplicationBodyInvalid invalid => PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_body", invalid.Reason),
            ReplicationBodyTooLarge tooLarge => PeerAuth.ErrorResult(StatusCodes.Status413PayloadTooLarge, "body_too_large", $"Decoded push body exceeds {tooLarge.LimitBytes} bytes."),
            ReplicationEncodingUnsupported unsupported => PeerAuth.ErrorResult(StatusCodes.Status415UnsupportedMediaType, "unsupported_encoding", $"Content-Encoding '{unsupported.Encoding}' is not supported; use identity, zstd, gzip, or br."),
        };
    }

    private async ValueTask<IResult> ApplyAsync(ReplicationPushRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.SourceNode) || string.Equals(request.SourceNode, config.NodeId, StringComparison.Ordinal))
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_source", "Push source node must be a different peer.");
        }

        if (!coordinator.ValidRelay(request, HttpContext.Request.Headers[PeerAuth.NodeHeaderName].ToString()))
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_relay", "Invalid replication relay.");
        }

        var outcome = await ReplicationPushApplier.ApplyItemAsync(
            coordinator,
            engine,
            config,
            logger,
            request.SourceNode,
            PlatformReplication.RequesterLayout(HttpContext),
            request.DatabaseKey,
            request.Entries,
            request.Skipped,
            request.RestoreEpoch,
            cancellationToken);
        if (outcome is ReplicationPushResponse applied && request.RelayTargets is not null)
        {
            var relayed = await coordinator.ForwardAsync(request, true, cancellationToken);
            return ReplicationPayloadResult.Create(HttpContext, applied with { Relayed = relayed }, ReplicationWireKind.Control, metrics);
        }

        return outcome switch
        {
            ReplicationPushResponse response => ReplicationPayloadResult.Create(HttpContext, response, ReplicationWireKind.Control, metrics),
            PushApplyError error => PeerAuth.ErrorResult(error.StatusCode, error.Code, error.Message),
        };
    }
}
