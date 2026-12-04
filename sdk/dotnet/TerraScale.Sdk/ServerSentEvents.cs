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

internal readonly record struct ChangeParseFailed(string Message);

internal readonly union ChangeParseOutcome(CollectionChangeEvent, ChangeParseFailed);

internal sealed class ServerSentEventReader(Stream stream, Action? onActivity = null) : IDisposable
{
    private readonly StreamReader _reader = new(stream, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false);
    private int? _retry;
    private string? _lastEventId;

    public string? LastEventId => _lastEventId;

    public void Dispose() => _reader.Dispose();

    public async Task<SseReadOutcome> NextAsync(CancellationToken cancellationToken)
    {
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
            onActivity?.Invoke();
            if (line.Length == 0)
            {
                if (hasData && data.Length > 0)
                {
                    return new ServerSentEvent(_lastEventId, eventType is { Length: > 0 } named ? named : "message", data.ToString(), _retry);
                }
                eventType = null;
                data.Clear();
                hasData = false;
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
                if (!value.Contains('\0', StringComparison.Ordinal))
                {
                    _lastEventId = value;
                }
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

    public static ChangeParseOutcome ToChangeEvent(ServerSentEvent sse, string? fallbackId)
    {
        ChangeEventWire? wire;
        try
        {
            wire = JsonSerializer.Deserialize(sse.Data, SdkJson.TypeInfo<ChangeEventWire>());
        }
        catch (JsonException ex)
        {
            return new ChangeParseFailed($"Event '{sse.EventType}' carried invalid JSON: {ex.Message}");
        }
        if (wire is null)
        {
            return new ChangeParseFailed($"Event '{sse.EventType}' carried a null payload.");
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

    public static string TerminationReason(ServerSentEvent sse)
    {
        try
        {
            return JsonSerializer.Deserialize(sse.Data, SdkJson.TypeInfo<ChangeEventWire>())?.Reason is { Length: > 0 } reason
                ? reason
                : sse.EventType;
        }
        catch (JsonException)
        {
            return sse.EventType;
        }
    }

    internal static (long Seq, long Hlc) ParseEventId(string eventId)
    {
        var parts = eventId.Split(':');
        if (parts.Length < 2
            || !long.TryParse(parts[^2], NumberStyles.None, CultureInfo.InvariantCulture, out var seq)
            || !long.TryParse(parts[^1], NumberStyles.None, CultureInfo.InvariantCulture, out var hlc))
        {
            return (0, 0);
        }
        return (seq, hlc);
    }
}

internal sealed class IdleWatchdog : IDisposable
{
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _target;
    private readonly TimeSpan _timeout;
    private readonly ITimer? _timer;
    private bool _fired;
    private bool _disposed;

    public IdleWatchdog(TimeProvider timeProvider, TimeSpan timeout, CancellationTokenSource target)
    {
        _target = target;
        _timeout = timeout;
        if (IsEnabled(timeout))
        {
            _timer = timeProvider.CreateTimer(static state => ((IdleWatchdog)state!).Fire(), this, timeout, Timeout.InfiniteTimeSpan);
        }
    }

    public bool Fired
    {
        get
        {
            lock (_gate)
            {
                return _fired;
            }
        }
    }

    public static bool IsEnabled(TimeSpan timeout) => timeout > TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan;

    public void Touch()
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                _timer?.Change(_timeout, Timeout.InfiniteTimeSpan);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
        }
        _timer?.Dispose();
    }

    private void Fire()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _fired = true;
            _ = _target.CancelAsync();
        }
    }
}
