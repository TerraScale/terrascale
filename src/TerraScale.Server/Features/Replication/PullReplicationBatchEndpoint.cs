using System.Text;
using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Databases;

namespace TerraScale.Server.Features.Replication;

public sealed class PullReplicationBatchEndpoint(
    PeerAuth peerAuth,
    DocumentEngine engine,
    ReplicationCoordinator coordinator,
    ReplicationConfig config,
    ReplicationWireMetrics metrics,
    TimeProvider timeProvider) : EndpointWithoutRequest<IResult>
{
    private const int EntryOverheadBytes = 256;

    public override void Configure()
    {
        Post("/internal/replication/pull/batch");
        AuthenticateInHandler();
        Tags("Replication");
        Metadata(new ExcludeFromDescriptionAttribute());
        Accepts<ReplicationPullBatchRequest>("application/json");
        Produces<ReplicationPullBatchResponse>(StatusCodes.Status200OK);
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
            PeerAuthorized => await ReadAndPullAsync(cancellationToken),
        };
    }

    private async ValueTask<IResult> ReadAndPullAsync(CancellationToken cancellationToken)
    {
        var body = await ReplicationCompression.ReadPullBatchRequestAsync(
            HttpContext.Request,
            metrics,
            config.IdleReadTimeout,
            timeProvider,
            cancellationToken);
        return body switch
        {
            ReplicationPullBatchRequest request => await PullBatchAsync(request, cancellationToken),
            ReplicationBodyInvalid invalid => PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_body", invalid.Reason),
            ReplicationBodyTooLarge tooLarge => PeerAuth.ErrorResult(StatusCodes.Status413PayloadTooLarge, "body_too_large", $"Decoded pull batch body exceeds {tooLarge.LimitBytes} bytes."),
            ReplicationEncodingUnsupported unsupported => PeerAuth.ErrorResult(StatusCodes.Status415UnsupportedMediaType, "unsupported_encoding", $"Content-Encoding '{unsupported.Encoding}' is not supported; use identity, zstd, gzip, or br."),
        };
    }

    private async ValueTask<IResult> PullBatchAsync(ReplicationPullBatchRequest request, CancellationToken cancellationToken)
    {
        if (request.Databases is null)
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_batch", "Pull batch database list is required.");
        }

        if (request.Databases.Count > ReplicationCompression.MaxPullBatchItems)
        {
            return PeerAuth.ErrorResult(
                StatusCodes.Status400BadRequest,
                "batch_too_large",
                $"Pull batch contains {request.Databases.Count} database(s); maximum is {ReplicationCompression.MaxPullBatchItems}.");
        }

        var seen = new HashSet<string>(request.Databases.Count, StringComparer.Ordinal);
        for (var i = 0; i < request.Databases.Count; i++)
        {
            var item = request.Databases[i];
            if (item is null)
            {
                return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_batch", "Pull batch contains a null database item.");
            }

            if (item.DatabaseKey is not null && !seen.Add(item.DatabaseKey))
            {
                return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "duplicate_database", $"Duplicate database key '{item.DatabaseKey}' in pull batch.");
            }
        }

        var peerNode = HttpContext.Request.Headers[PeerAuth.NodeHeaderName].ToString();
        var peerRegion = coordinator.ResolvePeerRegion(peerNode);
        var remainingStoredBytes = ReplicationCompression.PullPagePayloadBytes(engine.MaxDocumentBytes);
        var results = new List<ReplicationPullBatchItemResult>(request.Databases.Count);

        for (var i = 0; i < request.Databases.Count; i++)
        {
            if (results.Count > 0 && remainingStoredBytes <= 0)
            {
                break;
            }

            var item = request.Databases[i];
            var (result, usedStoredBytes) = await PullSingleAsync(item, peerNode, peerRegion, Math.Max(1L, remainingStoredBytes), cancellationToken);
            results.Add(result);
            remainingStoredBytes -= usedStoredBytes;
        }

        metrics.RecordBatchPull(results.Count);
        return ReplicationPayloadResult.Create(
            HttpContext,
            new ReplicationPullBatchResponse(config.NodeId, results),
            ReplicationWireKind.Pull,
            metrics);
    }

    private async ValueTask<(ReplicationPullBatchItemResult Result, long UsedStoredBytes)> PullSingleAsync(
        ReplicationPullBatchItem item,
        string peerNode,
        string? peerRegion,
        long maxPayloadBytes,
        CancellationToken cancellationToken)
    {
        var databaseKey = item.DatabaseKey;
        if (!ReplicationCoordinator.IsReplicableDatabaseKey(databaseKey))
        {
            return (new ReplicationPullBatchItemResult(databaseKey ?? string.Empty, StatusCodes.Status400BadRequest, "invalid_database", "Database key is not replicable."), 0);
        }

        if (!PlatformReplication.AdmitsRequester(HttpContext, databaseKey))
        {
            var layout = PlatformReplication.RequesterLayout(HttpContext);
            return (new ReplicationPullBatchItemResult(databaseKey, StatusCodes.Status409Conflict, PlatformReplication.LayoutMismatchCode, PlatformReplication.MismatchMessage(databaseKey, layout)), 0);
        }

        if (item.Since < 0)
        {
            return (new ReplicationPullBatchItemResult(databaseKey, StatusCodes.Status400BadRequest, "invalid_since", "Since must be a non-negative integer."), 0);
        }

        var limit = item.Limit == 0 ? config.PullBatchSize : item.Limit;
        if (limit is < 1 or > ReplicationConfig.MaxPullBatchSize)
        {
            return (new ReplicationPullBatchItemResult(databaseKey, StatusCodes.Status400BadRequest, "invalid_limit", $"Limit must be between 1 and {ReplicationConfig.MaxPullBatchSize}."), 0);
        }

        if (peerRegion is not null && !await coordinator.IsRegionAllowedForPeerAsync(databaseKey, peerRegion, cancellationToken))
        {
            return (new ReplicationPullBatchItemResult(databaseKey, StatusCodes.Status403Forbidden, DatabaseRegions.ExcludedCode, $"Database '{databaseKey}' is not replicated to region '{peerRegion}'."), 0);
        }

        var readiness = await ColdOriginGuard.EnsureServableAsync(engine, coordinator, databaseKey, cancellationToken);
        switch (readiness)
        {
            case OriginMissing:
                return (new ReplicationPullBatchItemResult(
                    databaseKey,
                    StatusCodes.Status200OK,
                    Response: new ReplicationPullResponse(config.NodeId, databaseKey, 0, 0, false, []) { OriginMaxHlc = 0, Exists = false }), 0);
            case OriginColdUnavailable cold:
                return (new ReplicationPullBatchItemResult(
                    databaseKey,
                    StatusCodes.Status409Conflict,
                    ColdOriginGuard.ColdErrorCode,
                    $"Database '{cold.DatabaseKey}' is cold on this node and could not be hydrated: {cold.Reason}"), 0);
            case OriginHot:
                break;
        }

        var view = await coordinator.ReadRestoreEpochViewAsync(databaseKey, cancellationToken);
        switch (view)
        {
            case RestoreEpochView { AwaitingAdoption: true } epochs:
                coordinator.RequestCatchUp(databaseKey);
                return (new ReplicationPullBatchItemResult(
                    databaseKey,
                    StatusCodes.Status409Conflict,
                    RestoreEpochGuard.MismatchCode,
                    $"This node holds {databaseKey} at restore epoch {epochs.LocalApplied} but epoch {epochs.Authoritative} is authoritative and has not been adopted here yet; its copy is not served until it catches up."), 0);
            case StorageFailure failure:
                return (new ReplicationPullBatchItemResult(databaseKey, StatusCodes.Status500InternalServerError, "storage_error", failure.Detail), 0);
            case RestoreEpochView:
                break;
        }

        var pulled = await engine.PullOpLogBatchAsync(databaseKey, item.Since, limit, maxPayloadBytes, cancellationToken);
        return pulled switch
        {
            OpLogBatch served => BuildPulledItem(databaseKey, peerNode, item.Since, served),
            StorageFailure failure => (new ReplicationPullBatchItemResult(databaseKey, StatusCodes.Status409Conflict, "database_unavailable", failure.Detail), 0),
        };
    }

    private (ReplicationPullBatchItemResult Result, long UsedStoredBytes) BuildPulledItem(
        string databaseKey,
        string peerNode,
        long since,
        OpLogBatch served)
    {
        coordinator.NotePeerPulled(databaseKey, peerNode, since, served.RestoreEpoch);
        var response = new ReplicationPullResponse(
            config.NodeId,
            databaseKey,
            served.LastSeq,
            served.MaxHlc,
            served.HasMore,
            served.Entries)
        {
            OriginMaxHlc = served.OriginMaxHlc,
            RestoreEpoch = served.RestoreEpoch,
            Exists = true,
            SystemSeq = coordinator.SystemSeq,
            CompactedThrough = served.CompactedThrough,
            QueueCompactedThrough = served.QueueCompactedThrough,
        };
        return (new ReplicationPullBatchItemResult(databaseKey, StatusCodes.Status200OK, Response: response), EstimateStoredBytes(served.Entries));
    }

    private static long EstimateStoredBytes(IReadOnlyList<OpLogEntry> entries)
    {
        long total = 0;
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            total += Encoding.UTF8.GetByteCount(entry.Payload) + EntryOverheadBytes;
        }

        return total;
    }
}
