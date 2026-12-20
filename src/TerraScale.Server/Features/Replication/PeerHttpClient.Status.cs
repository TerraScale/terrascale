using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace TerraScale.Server.Features.Replication;

public readonly record struct PeerStatusRead(ReplicationStatusResponse Status, long? PeerClockMs, bool Unchanged)
{
    public long AnsweredAtMs { get; init; }

    public double RoundTripMs { get; init; } = -1;
}

public readonly union PeerSyncStatusOutcome(PeerStatusRead, PeerUnreachable, PeerRejected);

public sealed partial class PeerHttpClient
{
    private readonly ConcurrentDictionary<string, CachedPeerStatus> _statusCache = new(StringComparer.Ordinal);

    public async ValueTask<PeerSyncStatusOutcome> GetSyncStatusAsync(PeerDescriptor peer, bool hint, CancellationToken cancellationToken)
    {
        var outcome = await SendSyncStatusAsync(peer, hint, cancellationToken);
        if (outcome is PeerStatusRead read)
        {
            NotePeerCapabilities(peer.Node, read.Status.Capabilities);
        }

        NoteAnswer(peer, outcome switch
        {
            PeerStatusRead => true,
            PeerUnreachable => false,
            PeerRejected rejected => Answered(rejected),
        });
        return outcome;
    }

    private async ValueTask<PeerSyncStatusOutcome> SendSyncStatusAsync(PeerDescriptor peer, bool hint, CancellationToken cancellationToken)
    {
        var started = _timeProvider.GetTimestamp();
        using var timeout = new CancellationTokenSource(_config.RpcTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var token = linked.Token;
        _statusCache.TryGetValue(peer.Node, out var cached);
        try
        {
            using var message = CreateRequest(HttpMethod.Get, peer, "internal/replication/status");
            if (cached is not null)
            {
                message.Headers.TryAddWithoutValidation("If-None-Match", cached.Digest);
            }

            if (hint)
            {
                message.Headers.TryAddWithoutValidation(ReplicationStatusSync.HintHeader, "1");
            }

            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token);
            var timing = new StatusTiming(_timeProvider.GetUtcNow().ToUnixTimeMilliseconds(), _timeProvider.GetElapsedTime(started).TotalMilliseconds);
            NoteResponseEncodings(peer.Node, response);
            var clock = ReplicationStatusSync.ReadClock(HeaderValue(response.Headers, ReplicationStatusSync.ClockHeader));
            if (response.StatusCode == HttpStatusCode.NotModified && cached is not null)
            {
                return new PeerStatusRead(cached.Status, clock, Unchanged: true) { AnsweredAtMs = timing.AnsweredAtMs, RoundTripMs = timing.RoundTripMs };
            }

            if (!response.IsSuccessStatusCode)
            {
                _statusCache.TryRemove(peer.Node, out _);
                return Rejected(peer, response, started);
            }

            var digest = response.Headers.ETag?.ToString();
            return await ReadJsonResponseAsync<ReplicationStatusResponse, PeerSyncStatusOutcome>(
                peer,
                response,
                started,
                status => Remember(peer.Node, digest, status, clock) with { AnsweredAtMs = timing.AnsweredAtMs, RoundTripMs = timing.RoundTripMs },
                static rejected => rejected,
                token);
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

    private PeerStatusRead Remember(string peerNode, string? digest, ReplicationStatusResponse status, long? clock)
    {
        if (digest is { Length: > 0 })
        {
            _statusCache[peerNode] = new CachedPeerStatus(digest, status);
        }
        else
        {
            _statusCache.TryRemove(peerNode, out _);
        }

        return new PeerStatusRead(status, clock, Unchanged: false);
    }

    private static string? HeaderValue(HttpResponseHeaders headers, string name) =>
        headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    private sealed record CachedPeerStatus(string Digest, ReplicationStatusResponse Status);

    private readonly record struct StatusTiming(long AnsweredAtMs, double RoundTripMs);
}
