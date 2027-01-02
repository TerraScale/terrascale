using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace TerraScale.Server.Features.Replication;

public readonly union PushBatchOpsOutcome(ReplicationPushBatchResponse, PeerRouteMissing, PeerUnreachable, PeerRejected);

public readonly union PullBatchOpsOutcome(ReplicationPullBatchResponse, PeerRouteMissing, PeerUnreachable, PeerRejected);

public sealed partial class PeerHttpClient
{
    private static readonly TimeSpan CapabilityRecheckInterval = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<string, PeerWireCaps> _peerCaps = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _peerKeyAccess = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, ReplicationWireCapabilities> _pushFeatures = new(StringComparer.Ordinal);

    public bool SupportsRelay(string node) => _pushFeatures.GetValueOrDefault(node)?.Relay == true;

    public int RelayLimit(string node) => _pushFeatures.GetValueOrDefault(node) switch
    {
        { Relay: true, RelayLimit: > 0 } caps => Math.Min(caps.RelayLimit, ReplicationCoordinator.MaxRelayTargets),
        { Relay: true } => 8,
        _ => 0,
    };

    public bool SupportsDelta(string node) => _pushFeatures.GetValueOrDefault(node)?.BinaryDelta == true;

    public bool SupportsBatchPush(string peerNode) =>
        !_peerCaps.TryGetValue(peerNode, out var caps)
        || caps.BatchPush
        || IsProbeDue(caps.BatchPushRecheckAt);

    public bool SupportsBatchPull(string peerNode) =>
        !_peerCaps.TryGetValue(peerNode, out var caps)
        || caps.BatchPull
        || IsProbeDue(caps.BatchPullRecheckAt);

    public int KnownKeyAccess(string peerNode) => _peerKeyAccess.GetValueOrDefault(peerNode);

    public void NotePeerCapabilities(string peerNode, ReplicationWireCapabilities? capabilities)
    {
        if (capabilities is null) { _pushFeatures.TryRemove(peerNode, out _); }
        else { _pushFeatures[peerNode] = capabilities; }

        _peerKeyAccess[peerNode] = capabilities?.KeyAccess ?? 0;
        var recheckAt = NextRecheckStamp();
        if (capabilities is { } advertised)
        {
            _peerCaps[peerNode] = new PeerWireCaps(
                advertised.BatchPush,
                advertised.BatchPull,
                advertised.ZstdRequests,
                advertised.ZstdRequests,
                advertised.BatchPush ? long.MaxValue : recheckAt,
                advertised.BatchPull ? long.MaxValue : recheckAt,
                advertised.ZstdRequests ? long.MaxValue : recheckAt);
            return;
        }

        _peerCaps.AddOrUpdate(
            peerNode,
            static (_, stamp) => new PeerWireCaps(false, false, true, false, stamp, stamp, long.MaxValue),
            static (_, current, stamp) => current with
            {
                BatchPush = false,
                BatchPull = false,
                BatchPushRecheckAt = stamp,
                BatchPullRecheckAt = stamp,
            },
            recheckAt);
    }

    public ValueTask<PushBatchOpsOutcome> PushBatchAsync(
        PeerDescriptor peer,
        ReplicationPushBatchRequest request,
        CancellationToken cancellationToken) =>
        PushBatchEncodedAsync(peer, ReplicationCompression.EncodeJson(request), request.Batches.Count, cancellationToken);

    public async ValueTask<PushBatchOpsOutcome> PushBatchEncodedAsync(
        PeerDescriptor peer,
        EncodedReplicationPayload encoded,
        int itemCount,
        CancellationToken cancellationToken)
    {
        var outcome = await SendPushBatchEncodedAsync(peer, encoded, itemCount, cancellationToken);
        NoteAnswer(peer, outcome switch
        {
            ReplicationPushBatchResponse => true,
            PeerRouteMissing => true,
            PeerUnreachable => false,
            PeerRejected rejected => Answered(rejected),
        });
        return outcome;
    }

    public async ValueTask<PullBatchOpsOutcome> PullBatchAsync(
        PeerDescriptor peer,
        ReplicationPullBatchRequest request,
        CancellationToken cancellationToken)
    {
        var outcome = await SendPullBatchAsync(peer, request, cancellationToken);
        NoteAnswer(peer, outcome switch
        {
            ReplicationPullBatchResponse => true,
            PeerRouteMissing => true,
            PeerUnreachable => false,
            PeerRejected rejected => Answered(rejected),
        });
        return outcome;
    }

    private async ValueTask<PushBatchOpsOutcome> SendPushBatchEncodedAsync(
        PeerDescriptor peer,
        EncodedReplicationPayload encoded,
        int itemCount,
        CancellationToken cancellationToken)
    {
        var started = _timeProvider.GetTimestamp();
        using var timeout = new CancellationTokenSource(_config.RpcTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var token = linked.Token;
        try
        {
            var useZstd = encoded.Compressed && AllowsZstdRequest(peer.Node);
            var response = await SendEncodedPostAsync(peer, "internal/replication/push/batch", encoded, useZstd, ReplicationWireKind.Push, token);
            if (useZstd && ShouldFallbackFromZstd(peer.Node, response))
            {
                response.Dispose();
                MarkZstdRequestUnsupported(peer.Node);
                response = await SendEncodedPostAsync(peer, "internal/replication/push/batch", encoded, useZstd: false, ReplicationWireKind.Push, token);
            }
            else if (useZstd && response.IsSuccessStatusCode)
            {
                MarkZstdRequestSupported(peer.Node);
            }

            using (response)
            {
                NoteResponseEncodings(peer.Node, response);
                if (!response.IsSuccessStatusCode)
                {
                    if (IsTerraScaleRouteMissing(response))
                    {
                        MarkBatchPushUnsupported(peer.Node);
                        return new PeerRouteMissing(peer.Node);
                    }

                    return Rejected(peer, response, started);
                }

                _metrics.RecordBatchPush(itemCount);
                return await ReadJsonResponseAsync<ReplicationPushBatchResponse, PushBatchOpsOutcome>(
                    peer,
                    response,
                    started,
                    static parsed => parsed,
                    static rejected => rejected,
                    token);
            }
        }
        catch (HttpRequestException ex)
        {
            return new PeerUnreachable(peer.Node, ex.Message, started);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new PeerUnreachable(peer.Node, TimeoutReason, started);
        }
        catch (JsonException ex)
        {
            return new PeerRejected(peer.Node, 0, ex.Message, started);
        }
        catch (IOException ex)
        {
            return new PeerUnreachable(peer.Node, ex.Message, started);
        }
    }

    private async ValueTask<PullBatchOpsOutcome> SendPullBatchAsync(
        PeerDescriptor peer,
        ReplicationPullBatchRequest request,
        CancellationToken cancellationToken)
    {
        var started = _timeProvider.GetTimestamp();
        using var timeout = new CancellationTokenSource(_config.RpcTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var token = linked.Token;
        try
        {
            var encoded = ReplicationCompression.EncodeJson(request);
            var useZstd = encoded.Compressed && AllowsZstdRequest(peer.Node);
            var response = await SendEncodedPostAsync(peer, "internal/replication/pull/batch", encoded, useZstd, ReplicationWireKind.Control, token);
            if (useZstd && ShouldFallbackFromZstd(peer.Node, response))
            {
                response.Dispose();
                MarkZstdRequestUnsupported(peer.Node);
                response = await SendEncodedPostAsync(peer, "internal/replication/pull/batch", encoded, useZstd: false, ReplicationWireKind.Control, token);
            }
            else if (useZstd && response.IsSuccessStatusCode)
            {
                MarkZstdRequestSupported(peer.Node);
            }

            using (response)
            {
                NoteResponseEncodings(peer.Node, response);
                if (!response.IsSuccessStatusCode)
                {
                    if (IsTerraScaleRouteMissing(response))
                    {
                        MarkBatchPullUnsupported(peer.Node);
                        return new PeerRouteMissing(peer.Node);
                    }

                    return Rejected(peer, response, started);
                }

                return await ReadJsonResponseAsync<ReplicationPullBatchResponse, PullBatchOpsOutcome>(
                    peer,
                    response,
                    started,
                    static parsed => parsed,
                    static rejected => rejected,
                    token);
            }
        }
        catch (HttpRequestException ex)
        {
            return new PeerUnreachable(peer.Node, ex.Message, started);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new PeerUnreachable(peer.Node, TimeoutReason, started);
        }
        catch (JsonException ex)
        {
            return new PeerRejected(peer.Node, 0, ex.Message, started);
        }
        catch (IOException ex)
        {
            return new PeerUnreachable(peer.Node, ex.Message, started);
        }
    }

    private async ValueTask<HttpResponseMessage> SendEncodedPostAsync(
        PeerDescriptor peer,
        string relativePath,
        EncodedReplicationPayload encoded,
        bool useZstd,
        ReplicationWireKind wireKind,
        CancellationToken cancellationToken)
    {
        var payload = useZstd ? encoded.WirePayload : encoded.RawJson;
        using var message = CreateRequest(HttpMethod.Post, peer, relativePath);
        if (wireKind == ReplicationWireKind.Push)
        {
            message.Headers.TryAddWithoutValidation(ReplicationAck.Header, "1");
        }

        var content = new ByteArrayContent(payload);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        if (useZstd)
        {
            content.Headers.ContentEncoding.Add(ReplicationCompression.Encoding);
        }

        message.Content = content;
        var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        _metrics.RecordSent(wireKind, encoded.Standard?.RawLength ?? encoded.RawLength, payload.Length);
        if (encoded.Standard is { } standard)
        {
            if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnsupportedMediaType)
            {
                response.Dispose();
                _pushFeatures.TryRemove(peer.Node, out _);
                return await SendEncodedPostAsync(peer, relativePath, standard, useZstd && standard.Compressed, wireKind, cancellationToken);
            }

            if (response.IsSuccessStatusCode)
            {
                _metrics.RecordDelta((useZstd ? standard.WirePayload.Length : standard.RawLength) - payload.Length);
            }
        }

        return response;
    }

    private bool AllowsZstdRequest(string peerNode) =>
        !_peerCaps.TryGetValue(peerNode, out var caps)
        || caps.ZstdRequests
        || IsProbeDue(caps.ZstdRecheckAt);

    private bool IsZstdConfirmed(string peerNode) =>
        _peerCaps.TryGetValue(peerNode, out var caps) && caps.ZstdConfirmed;

    private void MarkZstdRequestSupported(string peerNode)
    {
        if (_peerCaps.TryGetValue(peerNode, out var current) && current.ZstdRequests && current.ZstdConfirmed)
        {
            return;
        }

        _peerCaps.AddOrUpdate(
            peerNode,
            static _ => new PeerWireCaps(true, true, true, true, long.MaxValue, long.MaxValue, long.MaxValue),
            static (_, existing) => existing with { ZstdRequests = true, ZstdConfirmed = true, ZstdRecheckAt = long.MaxValue });
    }

    private void NoteResponseEncodings(string peerNode, HttpResponseMessage response)
    {
        if (response.Content.Headers.ContentType?.MediaType == ReplicationAck.MediaType || ResponseAdvertisesZstd(response))
        {
            MarkZstdRequestSupported(peerNode);
        }
    }

    private static bool ResponseAdvertisesZstd(HttpResponseMessage response) =>
        response.Headers.TryGetValues(ReplicationCompression.SupportedEncodingsHeader, out var values)
        && ReplicationCompression.HeaderContainsEncoding(values, ReplicationCompression.Encoding);

    private bool ShouldFallbackFromZstd(string peerNode, HttpResponseMessage response) =>
        response.StatusCode == HttpStatusCode.UnsupportedMediaType
        || (response.StatusCode == HttpStatusCode.BadRequest
            && !IsZstdConfirmed(peerNode)
            && !ResponseAdvertisesZstd(response));

    private void MarkBatchPushUnsupported(string peerNode)
    {
        var stamp = NextRecheckStamp();
        _peerCaps.AddOrUpdate(
            peerNode,
            static (_, recheck) => new PeerWireCaps(false, true, true, false, recheck, long.MaxValue, long.MaxValue),
            static (_, current, recheck) => current with { BatchPush = false, BatchPushRecheckAt = recheck },
            stamp);
    }

    private void MarkBatchPullUnsupported(string peerNode)
    {
        var stamp = NextRecheckStamp();
        _peerCaps.AddOrUpdate(
            peerNode,
            static (_, recheck) => new PeerWireCaps(true, false, true, false, long.MaxValue, recheck, long.MaxValue),
            static (_, current, recheck) => current with { BatchPull = false, BatchPullRecheckAt = recheck },
            stamp);
    }

    private void MarkZstdRequestUnsupported(string peerNode)
    {
        var stamp = NextRecheckStamp();
        _peerCaps.AddOrUpdate(
            peerNode,
            static (_, recheck) => new PeerWireCaps(true, true, false, false, long.MaxValue, long.MaxValue, recheck),
            static (_, current, recheck) => current with { ZstdRequests = false, ZstdConfirmed = false, ZstdRecheckAt = recheck },
            stamp);
    }

    private bool IsProbeDue(long recheckAt) =>
        recheckAt != long.MaxValue && _timeProvider.GetTimestamp() >= recheckAt;

    private long NextRecheckStamp() =>
        _timeProvider.GetTimestamp() + (long)(CapabilityRecheckInterval.TotalSeconds * _timeProvider.TimestampFrequency);

    private readonly record struct PeerWireCaps(
        bool BatchPush,
        bool BatchPull,
        bool ZstdRequests,
        bool ZstdConfirmed,
        long BatchPushRecheckAt,
        long BatchPullRecheckAt,
        long ZstdRecheckAt);
}
