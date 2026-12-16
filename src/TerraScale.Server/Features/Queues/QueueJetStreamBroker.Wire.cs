using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Text.Json;
using NATS.Client.Core;
using NATS.Client.JetStream;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Queues;

public sealed partial class QueueJetStreamBroker
{
    private static readonly byte[] NoWaitPullPayload = "{\"batch\":1,\"no_wait\":true}"u8.ToArray();
    private static readonly byte[] OneSecondPullPayload = "{\"batch\":1,\"expires\":1000000000}"u8.ToArray();
    private static readonly byte[] AckPayload = "+ACK"u8.ToArray();
    private static readonly byte[] NakPayload = "-NAK"u8.ToArray();
    private static readonly byte[] WpiPayload = "+WPI"u8.ToArray();
    private static readonly NatsSubOpts AckSubOpts = new() { Timeout = BrokerOpTimeout, ThrowIfNoResponders = true };

    private readonly record struct BrokerMessage(byte[] Data, string? ReplyTo, ulong StreamSeq, INatsJSMsg<byte[]>? JsMsg);

    private static byte[] SerializeEnvelope(string id, long dispatchGen)
    {
        if (IsSafeJsonAscii(id))
        {
            ReadOnlySpan<byte> prefix = "{\"id\":\""u8;
            ReadOnlySpan<byte> mid = "\",\"dispatchGen\":"u8;
            Span<byte> genBuf = stackalloc byte[20];
            if (Utf8Formatter.TryFormat(dispatchGen, genBuf, out var genLen))
            {
                var total = prefix.Length + id.Length + mid.Length + genLen + 1;
                var output = GC.AllocateUninitializedArray<byte>(total);
                var dst = output.AsSpan();
                var pos = 0;
                prefix.CopyTo(dst);
                pos += prefix.Length;
                _ = Ascii.FromUtf16(id, dst.Slice(pos, id.Length), out var idLen);
                pos += idLen;
                mid.CopyTo(dst[pos..]);
                pos += mid.Length;
                genBuf[..genLen].CopyTo(dst[pos..]);
                pos += genLen;
                dst[pos] = (byte)'}';
                return output;
            }
        }
        return JsonSerializer.SerializeToUtf8Bytes(new BrokerEnvelope(id, dispatchGen), ServerJson.Options);
    }

    private static bool IsSafeJsonAscii(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c < 0x20 || c > 0x7E || c == '"' || c == '\\') { return false; }
        }
        return true;
    }

    private static bool TryDeserializeEnvelope(ReadOnlySpan<byte> data, out BrokerEnvelope envelope)
    {
        if (data.IsEmpty)
        {
            envelope = default;
            return false;
        }
        try
        {
            var reader = new Utf8JsonReader(data);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                envelope = default;
                return false;
            }
            string? id = null;
            var dispatchGen = 0L;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    if (!string.IsNullOrEmpty(id) && dispatchGen > 0)
                    {
                        envelope = new BrokerEnvelope(id, dispatchGen);
                        return true;
                    }
                    envelope = default;
                    return false;
                }
                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    envelope = default;
                    return false;
                }
                if (reader.ValueTextEquals("id"u8))
                {
                    if (!reader.Read() || reader.TokenType != JsonTokenType.String)
                    {
                        envelope = default;
                        return false;
                    }
                    id = reader.GetString();
                }
                else if (reader.ValueTextEquals("dispatchGen"u8))
                {
                    if (!reader.Read() || reader.TokenType != JsonTokenType.Number || !reader.TryGetInt64(out dispatchGen))
                    {
                        envelope = default;
                        return false;
                    }
                }
                else
                {
                    if (!reader.Read())
                    {
                        envelope = default;
                        return false;
                    }
                    reader.Skip();
                }
            }
        }
        catch (JsonException)
        {
        }
        envelope = default;
        return false;
    }

    private async ValueTask<BrokerMessage?> PullSingleDirectAsync(
        QueueChannelState channel,
        INatsJSConsumer consumer,
        TimeSpan? expires,
        CancellationToken cancellationToken)
    {
        if (_nats is null)
        {
            throw new InvalidOperationException("JetStream broker is not enabled.");
        }

        if (!channel.PullGate.Wait(0, CancellationToken.None))
        {
            return await PullSingleViaConsumerAsync(consumer, expires, cancellationToken).ConfigureAwait(false);
        }

        var resetSub = false;
        try
        {
            var sub = channel.DeliverSub;
            if (sub is not null && sub.Msgs.TryRead(out _))
            {
                await channel.ResetDeliverSubAsync().ConfigureAwait(false);
                sub = null;
            }
            if (sub is null)
            {
                var inbox = $"_INBOX.tsq_{Guid.NewGuid():N}";
                sub = await _nats.SubscribeCoreAsync<byte[]>(
                    inbox,
                    serializer: NatsDefaultSerializer<byte[]>.Default,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                channel.DeliverSub = sub;
            }

            byte[] requestPayload;
            TimeSpan readTimeout;
            if (expires is null)
            {
                requestPayload = NoWaitPullPayload;
                readTimeout = BrokerOpTimeout;
            }
            else if (expires.Value == TimeSpan.FromSeconds(1))
            {
                requestPayload = OneSecondPullPayload;
                readTimeout = TimeSpan.FromSeconds(1) + BrokerOpTimeout;
            }
            else
            {
                var ns = Math.Max(1_000_000L, (long)(expires.Value.TotalMilliseconds * 1_000_000.0));
                requestPayload = FormatPullExpiresPayload(ns);
                readTimeout = expires.Value + BrokerOpTimeout;
            }

            using var timeoutScope = new BrokerTimeoutScope(readTimeout, _time, cancellationToken);
            resetSub = true;
            await _nats.PublishAsync(
                channel.NextSubject,
                requestPayload,
                replyTo: sub.Subject,
                serializer: NatsDefaultSerializer<byte[]>.Default,
                cancellationToken: timeoutScope.Token).ConfigureAwait(false);

            NatsMsg<byte[]> reply;
            try
            {
                reply = await sub.Msgs.ReadAsync(timeoutScope.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new NatsNoReplyException();
            }

            if (reply.Headers is { Code: > 0 } headers)
            {
                if (headers.Code is 404 or 408)
                {
                    resetSub = false;
                    return null;
                }
                if (headers.Code >= 400)
                {
                    throw new NatsJSProtocolException(headers.Code, headers.Message, headers.MessageText);
                }
            }

            if (reply.HasNoResponders)
            {
                throw new NatsNoRespondersException();
            }

            resetSub = false;
            if (reply.Data is null || string.IsNullOrEmpty(reply.ReplyTo))
            {
                return null;
            }

            return new BrokerMessage(reply.Data, reply.ReplyTo, ParseStreamSeq(reply.ReplyTo), null);
        }
        finally
        {
            if (resetSub)
            {
                await channel.ResetDeliverSubAsync().ConfigureAwait(false);
            }
            channel.PullGate.Release();
        }
    }

    private async ValueTask<BrokerMessage?> PullSingleViaConsumerAsync(
        INatsJSConsumer consumer,
        TimeSpan? expires,
        CancellationToken cancellationToken)
    {
        if (expires is null)
        {
            using var timeout = CreateBrokerTimeout(cancellationToken);
            var opts = new NatsJSFetchOpts { MaxMsgs = 1 };
            await foreach (var msg in consumer.FetchNoWaitAsync<byte[]>(
                opts: opts,
                serializer: NatsDefaultSerializer<byte[]>.Default,
                cancellationToken: timeout.Token).ConfigureAwait(false))
            {
                return new BrokerMessage(msg.Data ?? [], msg.ReplyTo, msg.Metadata?.Sequence.Stream ?? 0UL, msg);
            }
            return null;
        }

        var nextOpts = new NatsJSNextOpts { Expires = expires.Value };
        var result = await consumer.NextAsync<byte[]>(
            serializer: NatsDefaultSerializer<byte[]>.Default,
            opts: nextOpts,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return result is { } next
            ? new BrokerMessage(next.Data ?? [], next.ReplyTo, next.Metadata?.Sequence.Stream ?? 0UL, next)
            : null;
    }

    private static byte[] FormatPullExpiresPayload(long expiresNs)
    {
        ReadOnlySpan<byte> prefix = "{\"batch\":1,\"expires\":"u8;
        Span<byte> numBuf = stackalloc byte[24];
        _ = Utf8Formatter.TryFormat(expiresNs, numBuf, out var numLen);
        var payload = GC.AllocateUninitializedArray<byte>(prefix.Length + numLen + 1);
        prefix.CopyTo(payload);
        numBuf[..numLen].CopyTo(payload.AsSpan(prefix.Length));
        payload[^1] = (byte)'}';
        return payload;
    }

    private static byte[] FormatNakDelayPayload(long delayMs)
    {
        ReadOnlySpan<byte> prefix = "-NAK {\"delay\":"u8;
        Span<byte> numBuf = stackalloc byte[24];
        var delayNs = checked(delayMs * 1_000_000L);
        _ = Utf8Formatter.TryFormat(delayNs, numBuf, out var numLen);
        var payload = GC.AllocateUninitializedArray<byte>(prefix.Length + numLen + 1);
        prefix.CopyTo(payload);
        numBuf[..numLen].CopyTo(payload.AsSpan(prefix.Length));
        payload[^1] = (byte)'}';
        return payload;
    }

    private static ulong ParseStreamSeq(string? replyTo)
    {
        if (string.IsNullOrEmpty(replyTo))
        {
            return 0UL;
        }
        var span = replyTo.AsSpan();
        var tokens = 1;
        for (var i = 0; i < span.Length; i++)
        {
            if (span[i] == '.') { tokens++; }
        }
        var targetIndex = tokens == 9 ? 5 : tokens >= 11 ? 7 : -1;
        if (targetIndex < 0)
        {
            return 0UL;
        }
        var current = 0;
        var start = 0;
        for (var i = 0; i <= span.Length; i++)
        {
            if (i == span.Length || span[i] == '.')
            {
                if (current == targetIndex)
                {
                    return ulong.TryParse(span[start..i], NumberStyles.None, CultureInfo.InvariantCulture, out var seq) ? seq : 0UL;
                }
                current++;
                start = i + 1;
            }
        }
        return 0UL;
    }

    private async Task SafeAckAsync(BrokerMessage msg, bool doubleAck, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CreateBrokerTimeout(cancellationToken);
            if (msg.JsMsg is { } jsMsg)
            {
                var opts = doubleAck ? new AckOpts { DoubleAck = true } : (AckOpts?)null;
                await jsMsg.AckAsync(opts, timeout.Token).ConfigureAwait(false);
                return;
            }
            if (_nats is null || string.IsNullOrEmpty(msg.ReplyTo))
            {
                return;
            }
            if (doubleAck)
            {
                _ = await _nats.RequestAsync<byte[], byte[]>(
                    msg.ReplyTo,
                    AckPayload,
                    requestSerializer: NatsDefaultSerializer<byte[]>.Default,
                    replySerializer: NatsDefaultSerializer<byte[]>.Default,
                    replyOpts: AckSubOpts,
                    cancellationToken: timeout.Token).ConfigureAwait(false);
            }
            else
            {
                await _nats.PublishAsync(
                    msg.ReplyTo,
                    AckPayload,
                    serializer: NatsDefaultSerializer<byte[]>.Default,
                    cancellationToken: timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogBrokerWarning(_logger, "ack", ex.GetType().Name);
        }
    }

    private async Task SafeNakAsync(BrokerMessage msg, long delayMs, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CreateBrokerTimeout(cancellationToken);
            if (msg.JsMsg is { } jsMsg)
            {
                var opts = delayMs > 0 ? new AckOpts { NakDelay = TimeSpan.FromMilliseconds(delayMs) } : (AckOpts?)null;
                await jsMsg.NakAsync(opts, timeout.Token).ConfigureAwait(false);
                return;
            }
            if (_nats is null || string.IsNullOrEmpty(msg.ReplyTo))
            {
                return;
            }
            var payload = delayMs > 0 ? FormatNakDelayPayload(delayMs) : NakPayload;
            await _nats.PublishAsync(
                msg.ReplyTo,
                payload,
                serializer: NatsDefaultSerializer<byte[]>.Default,
                cancellationToken: timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogBrokerWarning(_logger, "nak", ex.GetType().Name);
        }
    }

    private async Task SafeAckProgressAsync(BrokerMessage msg, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CreateBrokerTimeout(cancellationToken);
            if (msg.JsMsg is { } jsMsg)
            {
                await jsMsg.AckProgressAsync(cancellationToken: timeout.Token).ConfigureAwait(false);
                return;
            }
            if (_nats is null || string.IsNullOrEmpty(msg.ReplyTo))
            {
                return;
            }
            await _nats.PublishAsync(
                msg.ReplyTo,
                WpiPayload,
                serializer: NatsDefaultSerializer<byte[]>.Default,
                cancellationToken: timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogBrokerWarning(_logger, "ack_progress", ex.GetType().Name);
        }
    }
}
