using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Engine;

namespace TerraScale.Server.Features.Replication;

public sealed class PushReplicationBatchEndpoint(
    PeerAuth peerAuth,
    ReplicationCoordinator coordinator,
    DocumentEngine engine,
    ReplicationConfig config,
    ReplicationWireMetrics metrics,
    TimeProvider timeProvider,
    ILogger<PushReplicationBatchEndpoint> logger) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post("/internal/replication/push/batch");
        AuthenticateInHandler();
        Tags("Replication");
        Metadata(new ExcludeFromDescriptionAttribute());
        Accepts<ReplicationPushBatchRequest>("application/json");
        Produces<ReplicationPushBatchResponse>(StatusCodes.Status200OK);
        Produces<ReplicationError>(StatusCodes.Status400BadRequest);
        Produces<ReplicationError>(StatusCodes.Status401Unauthorized);
        Produces<ReplicationError>(StatusCodes.Status403Forbidden);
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
        var body = await ReplicationCompression.ReadPushBatchRequestAsync(
            HttpContext.Request,
            metrics,
            config.IdleReadTimeout,
            timeProvider,
            cancellationToken);
        return body switch
        {
            ReplicationPushBatchRequest request => await ApplyBatchAsync(request, cancellationToken),
            ReplicationBodyInvalid invalid => PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_body", invalid.Reason),
            ReplicationBodyTooLarge tooLarge => PeerAuth.ErrorResult(StatusCodes.Status413PayloadTooLarge, "body_too_large", $"Decoded push batch body exceeds {tooLarge.LimitBytes} bytes."),
            ReplicationEncodingUnsupported unsupported => PeerAuth.ErrorResult(StatusCodes.Status415UnsupportedMediaType, "unsupported_encoding", $"Content-Encoding '{unsupported.Encoding}' is not supported; use identity or zstd."),
        };
    }

    private async ValueTask<IResult> ApplyBatchAsync(ReplicationPushBatchRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.SourceNode) || string.Equals(request.SourceNode, config.NodeId, StringComparison.Ordinal))
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_source", "Push source node must be a different peer.");
        }

        if (request.Batches is null)
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_batch", "Push batch list is required.");
        }

        if (request.Batches.Count > ReplicationCompression.MaxPushBatchItems)
        {
            return PeerAuth.ErrorResult(
                StatusCodes.Status400BadRequest,
                "batch_too_large",
                $"Push batch contains {request.Batches.Count} item(s); maximum is {ReplicationCompression.MaxPushBatchItems}.");
        }

        var totalEntries = 0;
        for (var i = 0; i < request.Batches.Count; i++)
        {
            var item = request.Batches[i];
            if (item is null)
            {
                return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_batch", "Push batch contains a null item.");
            }

            if (item.Entries is { Count: > 0 } entries)
            {
                totalEntries += entries.Count;
                if (totalEntries > ReplicationCompression.MaxPushBatchEntriesTotal)
                {
                    return PeerAuth.ErrorResult(
                        StatusCodes.Status400BadRequest,
                        "batch_too_large",
                        $"Push batch exceeds the {ReplicationCompression.MaxPushBatchEntriesTotal}-entry limit.");
                }
            }
        }

        var results = new List<ReplicationPushBatchItemResult>(request.Batches.Count);
        var sourceLayout = PlatformReplication.RequesterLayout(HttpContext);
        for (var i = 0; i < request.Batches.Count; i++)
        {
            var item = request.Batches[i];
            var outcome = await ReplicationPushApplier.ApplyItemAsync(
                coordinator,
                engine,
                config,
                logger,
                request.SourceNode,
                sourceLayout,
                item.DatabaseKey,
                item.Entries,
                item.Skipped,
                item.RestoreEpoch,
                cancellationToken);
            results.Add(outcome switch
            {
                ReplicationPushResponse ok => new ReplicationPushBatchItemResult(item.DatabaseKey, StatusCodes.Status200OK, Response: ok),
                PushApplyError err => new ReplicationPushBatchItemResult(item.DatabaseKey, err.StatusCode, err.Code, err.Message),
            });
        }

        return ReplicationPayloadResult.Create(
            HttpContext,
            new ReplicationPushBatchResponse(config.NodeId, results),
            ReplicationWireKind.Control,
            metrics);
    }
}
