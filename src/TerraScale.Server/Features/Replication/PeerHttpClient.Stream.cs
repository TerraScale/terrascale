using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;

namespace TerraScale.Server.Features.Replication;

public sealed partial class PeerHttpClient
{
    private readonly ConcurrentDictionary<string, PushSession> _streams = new(StringComparer.Ordinal);

    private readonly ITimer _streamCleanup;

    private void CloseIdleStreams()
    {
        var now = _timeProvider.GetTimestamp();
        foreach (var pair in _streams)
        {
            var session = pair.Value;
            if (Interlocked.CompareExchange(ref session.Busy, 1, 0) != 0) { continue; }
            if (now >= session.RetryAt && _timeProvider.GetElapsedTime(session.LastUsed, now) >= PushStream.Idle
                && _streams.TryRemove(pair))
            {
                session.Dispose();
                continue;
            }

            Volatile.Write(ref session.Busy, 0);
        }
    }

    private sealed class PushSession : IDisposable
    {
        public int Busy;
        public string? Address;
        public HttpResponseMessage? Upgrade;
        public Stream? Connection;
        public long LastUsed;
        public long RetryAt;
        public byte[] Reply { get; } = new byte[PushStream.MaxAckBytes];

        public void Dispose()
        {
            Upgrade?.Dispose();
            Upgrade = null;
            Connection = null;
        }
    }

    private async ValueTask<PushOpsOutcome> SendStreamAsync(PeerDescriptor peer, EncodedReplicationPayload encoded, CancellationToken cancellationToken)
    {
        var session = _streams.GetOrAdd(peer.Node, static _ => new PushSession());
        if (Interlocked.CompareExchange(ref session.Busy, 1, 0) != 0)
        {
            return await PushHttpAsync(peer, encoded, cancellationToken);
        }

        try
        {
            var started = _timeProvider.GetTimestamp();
            if (session.Address != peer.Url || _timeProvider.GetElapsedTime(session.LastUsed, started) >= PushStream.Idle)
            {
                session.Dispose();
            }

            if (started >= session.RetryAt)
            {
                using var timeout = new CancellationTokenSource(_config.RpcTimeout, _timeProvider);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
                try
                {
                    var stream = session.Connection ?? await OpenStreamAsync(peer, session, linked.Token);
                    if (stream is not null)
                    {
                        var body = encoded.WirePayload;
                        await PushStream.WriteAsync(stream, encoded.Compressed ? body.Length : -body.Length, body, linked.Token);
                        _metrics.RecordSent(ReplicationWireKind.Push, encoded.Standard?.RawLength ?? encoded.RawLength, body.Length);
                        var length = await PushStream.ReadAsync(stream, session.Reply, linked.Token);
                        if (length is <= -400 and >= -599)
                        {
                            session.LastUsed = _timeProvider.GetTimestamp();
                            var rejection = new PeerRejected(peer.Node, -length, "Push rejected by peer.", started);
                            NoteAnswer(peer, Answered(rejection));
                            return rejection;
                        }

                        if (length is > 0 and <= PushStream.MaxAckBytes)
                        {
                            await stream.ReadExactlyAsync(session.Reply.AsMemory(0, length), linked.Token);
                            var ack = ReplicationAck.Decode<ReplicationPushResponse>(session.Reply.AsSpan(0, length));
                            if (ack.Node == peer.Node)
                            {
                                session.LastUsed = _timeProvider.GetTimestamp();
                                _metrics.RecordReceived(length, length);
                                NoteAnswer(peer, answered: true);
                                return ack;
                            }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    session.Dispose();
                    cancellationToken.ThrowIfCancellationRequested();
                    return new PeerUnreachable(peer.Node, TimeoutReason, started);
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or ObjectDisposedException)
                {
                    session.Dispose();
                    cancellationToken.ThrowIfCancellationRequested();
                }

                session.Dispose();
                session.RetryAt = NextRecheckStamp();
            }
        }
        finally
        {
            Volatile.Write(ref session.Busy, 0);
        }

        return await PushHttpAsync(peer, encoded, cancellationToken);
    }

    private async ValueTask<Stream?> OpenStreamAsync(PeerDescriptor peer, PushSession session, CancellationToken token)
    {
        using var message = CreateRequest(HttpMethod.Get, peer, PushStream.Path);
        message.Headers.Connection.Add("Upgrade");
        message.Headers.TryAddWithoutValidation("Upgrade", PushStream.Protocol);
        var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token);
        session.Upgrade = response;
        if (response.StatusCode != HttpStatusCode.SwitchingProtocols ||
            !response.Headers.Upgrade.Any(static value => value.Name == PushStream.Protocol))
        {
            return null;
        }

        session.Address = peer.Url;
        session.Connection = await response.Content.ReadAsStreamAsync(token);
        return session.Connection;
    }
}
