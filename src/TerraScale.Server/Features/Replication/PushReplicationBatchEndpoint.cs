using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Infrastructure;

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
    private const int MaxBatchApplyParallelism = 4;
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
            ReplicationEncodingUnsupported unsupported => PeerAuth.ErrorResult(StatusCodes.Status415UnsupportedMediaType, "unsupported_encoding", $"Content-Encoding '{unsupported.Encoding}' is not supported; use identity, zstd, gzip, or br."),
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

        var sourceLayout = PlatformReplication.RequesterLayout(HttpContext);
        var batches = request.Batches;
        var results = new ReplicationPushBatchItemResult[batches.Count];
        if (batches.Count == 1)
        {
            results[0] = await ApplySingleItemAsync(request.SourceNode, sourceLayout, batches[0], cancellationToken);
        }
        else if (batches.Count > 1)
        {
            List<int>? systemIndices = null;
            Dictionary<string, List<int>>? tenantGroups = null;
            for (var i = 0; i < batches.Count; i++)
            {
                var key = batches[i].DatabaseKey;
                if (PlatformReplication.IsStore(key))
                {
                    (systemIndices ??= []).Add(i);
                }
                else
                {
                    tenantGroups ??= new Dictionary<string, List<int>>(batches.Count, StringComparer.Ordinal);
                    if (!tenantGroups.TryGetValue(key, out var group))
                    {
                        group = new List<int>(1);
                        tenantGroups[key] = group;
                    }

                    group.Add(i);
                }
            }

            if (systemIndices is not null)
            {
                for (var i = 0; i < systemIndices.Count; i++)
                {
                    var idx = systemIndices[i];
                    results[idx] = await ApplySingleItemAsync(request.SourceNode, sourceLayout, batches[idx], cancellationToken);
                }
            }

            if (tenantGroups is { Count: 1 })
            {
                foreach (var group in tenantGroups.Values)
                {
                    for (var i = 0; i < group.Count; i++)
                    {
                        var idx = group[i];
                        results[idx] = await ApplySingleItemAsync(request.SourceNode, sourceLayout, batches[idx], cancellationToken);
                    }
                }
            }
            else if (tenantGroups is { Count: > 1 })
            {
                var options = new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Min(MaxBatchApplyParallelism, tenantGroups.Count),
                    CancellationToken = cancellationToken,
                };
                await Parallel.ForEachAsync(
                    tenantGroups.Values,
                    options,
                    async (group, ct) =>
                    {
                        for (var i = 0; i < group.Count; i++)
                        {
                            var idx = group[i];
                            results[idx] = await ApplySingleItemAsync(request.SourceNode, sourceLayout, batches[idx], ct);
                        }
                    });
            }
        }

        return ReplicationPayloadResult.Create(
            HttpContext,
            new ReplicationPushBatchResponse(config.NodeId, results) { FilesKept = await coordinator.KeepPushedFilesAsync(request.SourceNode, request.Files, cancellationToken) },
            ReplicationWireKind.Control,
            metrics);
    }

    private async ValueTask<ReplicationPushBatchItemResult> ApplySingleItemAsync(
        string sourceNode,
        string? sourceLayout,
        ReplicationPushBatchItem item,
        CancellationToken cancellationToken)
    {
        var outcome = await ReplicationPushApplier.ApplyItemAsync(
            coordinator,
            engine,
            config,
            logger,
            sourceNode,
            sourceLayout,
            item.DatabaseKey,
            item.Entries,
            item.Skipped,
            item.RestoreEpoch,
            cancellationToken);
        return outcome switch
        {
            ReplicationPushResponse ok => new ReplicationPushBatchItemResult(item.DatabaseKey, StatusCodes.Status200OK, Response: ok),
            PushApplyError err => new ReplicationPushBatchItemResult(item.DatabaseKey, err.StatusCode, err.Code, err.Message),
        };
    }
}
