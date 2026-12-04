using System.Globalization;
using System.Text;
using System.Text.Json;

namespace TerraScale.Sdk;

internal sealed class SseConnection(HttpResponseMessage response, Stream stream) : IAsyncDisposable
{
    public HttpResponseMessage Response { get; } = response;

    public Stream Stream { get; } = stream;

    public async ValueTask DisposeAsync()
    {
        await Stream.DisposeAsync().ConfigureAwait(false);
        Response.Dispose();
    }
}

internal readonly union SseOpenOutcome(SseConnection, ApiFailure) : ISdkOutcome<SseOpenOutcome>
{
    static SseOpenOutcome ISdkOutcome<SseOpenOutcome>.FromFailure(ApiFailure failure) => failure;
}

internal readonly record struct SseStreamEnded(string Reason);

internal readonly union SseReadOutcome(ServerSentEvent, SseStreamEnded, TransportFailure);

internal sealed class ServerSentEventReader(Stream stream) : IDisposable
{
    private readonly StreamReader _reader = new(stream, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false);
    private int? _retry;

    public void Dispose() => _reader.Dispose();

    public async Task<SseReadOutcome> NextAsync(CancellationToken cancellationToken)
    {
        string? id = null;
        string? eventType = null;
        var data = new StringBuilder();
        var hasData = false;
        while (true)
        {
            string? line;
            try
            {
                line = await _reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return new SseStreamEnded("cancelled");
            }
            catch (IOException ex)
            {
                return new TransportFailure(ex.Message);
            }
            catch (HttpRequestException ex)
            {
                return new TransportFailure(ex.Message);
            }
            catch (ObjectDisposedException)
            {
                return new SseStreamEnded("disposed");
            }

            if (line is null)
            {
                return new SseStreamEnded("end_of_stream");
            }
            if (line.Length == 0)
            {
                if (hasData || eventType is not null)
                {
                    return new ServerSentEvent(id, eventType ?? "message", data.ToString(), _retry);
                }
                continue;
            }
            if (line[0] == ':')
            {
                continue;
            }
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            var field = colon < 0 ? line : line[..colon];
            var value = colon < 0 ? string.Empty : line[(colon + 1)..];
            if (value.Length > 0 && value[0] == ' ')
            {
                value = value[1..];
            }
            if (field == "id")
            {
                id = value;
            }
            else if (field == "event")
            {
                eventType = value;
            }
            else if (field == "data")
            {
                if (hasData)
                {
                    data.Append('\n');
                }
                data.Append(value);
                hasData = true;
            }
            else if (field == "retry" && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var ms))
            {
                _retry = ms;
            }
        }
    }

    public static CollectionChangeEvent? ToChangeEvent(ServerSentEvent sse, string? fallbackId)
    {
        ChangeEventWire? wire;
        try
        {
            wire = sse.Data.Length == 0 ? new ChangeEventWire() : JsonSerializer.Deserialize(sse.Data, SdkJson.TypeInfo<ChangeEventWire>());
        }
        catch (JsonException)
        {
            return null;
        }
        if (wire is null)
        {
            return null;
        }
        var eventType = sse.EventType is { Length: > 0 } named && named != "message" ? named : wire.EventType ?? "message";
        var overflow = string.Equals(eventType, ChangeEventTypes.Overflow, StringComparison.Ordinal);
        var eventId = (overflow ? wire.LastEventId ?? sse.Id : sse.Id) ?? fallbackId ?? string.Empty;
        var (idSeq, idHlc) = ParseEventId(eventId);
        return new CollectionChangeEvent(
            eventId,
            wire.Seq != 0 ? wire.Seq : idSeq,
            wire.Hlc != 0 ? wire.Hlc : idHlc,
            wire.OpId ?? string.Empty,
            wire.OriginNode ?? string.Empty,
            eventType,
            wire.Database ?? string.Empty,
            wire.Collection ?? string.Empty,
            wire.DocumentId ?? string.Empty,
            wire.Document is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } document ? document : null,
            wire.Timestamp ?? DateTimeOffset.MinValue,
            overflow ? wire.Reason ?? string.Empty : null);
    }

    private static (long Seq, long Hlc) ParseEventId(string eventId)
    {
        var colon = eventId.IndexOf(':', StringComparison.Ordinal);
        if (colon <= 0
            || !long.TryParse(eventId.AsSpan(0, colon), NumberStyles.None, CultureInfo.InvariantCulture, out var seq)
            || !long.TryParse(eventId.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var hlc))
        {
            return (0, 0);
        }
        return (seq, hlc);
    }
}
