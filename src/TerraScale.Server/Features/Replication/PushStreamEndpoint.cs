using System.Buffers;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Engine;

namespace TerraScale.Server.Features.Replication;

public sealed class PushStreamEndpoint(
    PeerAuth auth,
    ReplicationCoordinator coordinator,
    DocumentEngine engine,
    ReplicationConfig config,
    ReplicationWireMetrics metrics,
    TimeProvider timeProvider,
    IHostApplicationLifetime lifetime,
    ILogger<PushStreamEndpoint> logger) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/" + PushStream.Path);
        AuthenticateInHandler();
        Tags("Replication");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var access = auth.Verify(HttpContext);
        if (access is PeerUnauthorized denied) { return PeerAuth.UnauthorizedResult(denied); }
        if (access is PeerRefused refused) { return PeerAuth.RefusedResult(refused); }
        var sender = HttpContext.Request.Headers[PeerAuth.NodeHeaderName].ToString();
        if (string.IsNullOrWhiteSpace(sender) || sender == config.NodeId ||
            HttpContext.Request.Headers.Upgrade != PushStream.Protocol ||
            HttpContext.Features.Get<IHttpUpgradeFeature>() is not { IsUpgradableRequest: true } upgrade)
        {
            return Results.BadRequest();
        }

        var layout = PlatformReplication.RequesterLayout(HttpContext);
        HttpContext.Response.Headers.Upgrade = PushStream.Protocol;
        await using var stream = await upgrade.UpgradeAsync();
        using var deadline = new CancellationTokenSource(PushStream.Idle, timeProvider);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.ApplicationStopping, deadline.Token);
        var prefix = new byte[PushStream.Prefix];
        try
        {
            while (!stop.IsCancellationRequested)
            {
                deadline.CancelAfter(PushStream.Idle);
                var length = await PushStream.ReadAsync(stream, prefix, stop.Token);
                if (length is 0 or > PushStream.MaxPushBytes or < -PushStream.MaxPushBytes) { break; }
                deadline.CancelAfter(config.RpcTimeout);
                var body = await ReadBodyAsync(stream, length, stop.Token);
                if (body is not ReplicationPushRequest request || request.SourceNode != sender || coordinator.IsFormerPeer(sender)) { break; }
                var outcome = await PushReplicationOpsEndpoint.ApplyPushAsync(request, sender, layout, coordinator, engine, config, logger, stop.Token);
                if (outcome is PushApplyError error)
                {
                    await PushStream.WriteAsync(stream, -error.StatusCode, ReadOnlyMemory<byte>.Empty, stop.Token);
                    continue;
                }

                if (outcome is not ReplicationPushResponse applied || ReplicationAck.Encode(applied) is not { } ack) { break; }
                await PushStream.WriteAsync(stream, ack.Length, ack, stop.Token);
                metrics.RecordSent(ReplicationWireKind.Control, ack.Length, ack.Length);
                metrics.RecordBinaryAcknowledgement();
                metrics.RecordStreamPush();
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (IOException) { }

        return Results.Empty;
    }

    private async ValueTask<PushBodyOutcome> ReadBodyAsync(Stream stream, int length, CancellationToken token)
    {
        var size = Math.Abs(length);
        var bytes = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            await stream.ReadExactlyAsync(bytes.AsMemory(0, size), token);
            if (length < 0) { return ReplicationCompression.ParsePush(new DecodedPayload(bytes.AsMemory(0, size), size), metrics); }
            using var source = new MemoryStream(bytes, 0, size, writable: false);
            var decoded = await ReplicationCompression.DecodeAsync(source, WireEncoding.Zstd,
                ReplicationCompression.MaxControlBytes, ReplicationCompression.MaxControlWireBytes, token);
            return decoded switch
            {
                DecodedPayload payload => ReplicationCompression.ParsePush(payload, metrics),
                ReplicationBodyInvalid invalid => invalid,
                ReplicationBodyTooLarge tooLarge => tooLarge,
            };
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes);
        }
    }
}
