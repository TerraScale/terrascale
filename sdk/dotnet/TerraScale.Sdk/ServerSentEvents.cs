using System.Buffers;
using System.Globalization;
using System.IO.Pipelines;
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

internal sealed class ServerSentEventReader : IDisposable
{
    private const byte LineFeed = (byte)'\n';

    private const byte CarriageReturn = (byte)'\r';

    private const string DefaultEventType = "message";

    private readonly PipeReader _reader;
    private readonly Action? _onActivity;
    private readonly PooledBufferWriter _data = new();
    private PooledBufferWriter? _scratch;
    private string? _eventType;
    private bool _hasData;
    private bool _bomChecked;
    private bool _skipLineFeed;
    private bool _disposed;
    private int? _retry;
    private string? _lastEventId;

    public ServerSentEventReader(Stream stream, Action? onActivity = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        _reader = PipeReader.Create(stream, new StreamPipeReaderOptions(leaveOpen: false));
        _onActivity = onActivity;
    }

    public string? LastEventId => _lastEventId;

    private static ReadOnlySpan<byte> LineBreaks => "\r\n"u8;

    private static ReadOnlySpan<byte> ByteOrderMark => [0xEF, 0xBB, 0xBF];

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _reader.Complete();
        _data.Dispose();
        _scratch?.Dispose();
    }

    public async Task<SseReadOutcome> NextAsync(CancellationToken cancellationToken)
    {
        if (_disposed)
        {
            return new SseStreamEnded("disposed");
        }
        _eventType = null;
        _data.Clear();
        _hasData = false;
        while (true)
        {
            ReadResult result;
            try
            {
                result = await _reader.ReadAsync(cancellationToken).ConfigureAwait(false);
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
            catch (InvalidOperationException) when (_disposed)
            {
                return new SseStreamEnded("disposed");
            }

            if (result.IsCanceled)
            {
                _reader.AdvanceTo(result.Buffer.Start);
                return new SseStreamEnded("cancelled");
            }
            var buffer = result.Buffer;
            if (!_bomChecked)
            {
                if (!result.IsCompleted && buffer.Length < ByteOrderMark.Length && IsByteOrderMarkPrefix(buffer))
                {
                    _reader.AdvanceTo(buffer.Start, buffer.End);
                    continue;
                }
                _bomChecked = true;
                if (StartsWithByteOrderMark(buffer))
                {
                    buffer = buffer.Slice(ByteOrderMark.Length);
                }
            }
            while (TryReadLine(ref buffer, out var line))
            {
                if (ProcessLine(line) is { } dispatched)
                {
                    _reader.AdvanceTo(buffer.Start);
                    return dispatched;
                }
            }
            if (result.IsCompleted)
            {
                if (!buffer.IsEmpty)
                {
                    _ = ProcessLine(buffer);
                }
                _reader.AdvanceTo(buffer.End);
                return new SseStreamEnded("end_of_stream");
            }
            _reader.AdvanceTo(buffer.Start, buffer.End);
        }
    }

    private bool TryReadLine(ref ReadOnlySequence<byte> buffer, out ReadOnlySequence<byte> line)
    {
        var reader = new SequenceReader<byte>(buffer);
        if (_skipLineFeed && !reader.End)
        {
            _ = reader.IsNext(LineFeed, advancePast: true);
            _skipLineFeed = false;
        }
        if (!reader.TryReadToAny(out line, LineBreaks, advancePastDelimiter: false))
        {
            buffer = buffer.Slice(reader.Position);
            return false;
        }
        _ = reader.TryRead(out var terminator);
        if (terminator == CarriageReturn && !reader.IsNext(LineFeed, advancePast: true) && reader.End)
        {
            _skipLineFeed = true;
        }
        buffer = buffer.Slice(reader.Position);
        return true;
    }

    private ServerSentEvent? ProcessLine(ReadOnlySequence<byte> line)
    {
        if (line.IsSingleSegment)
        {
            return ProcessLine(line.FirstSpan);
        }
        var scratch = _scratch ??= new PooledBufferWriter((int)Math.Min(line.Length, int.MaxValue));
        scratch.Clear();
        foreach (var segment in line)
        {
            scratch.Write(segment.Span);
        }
        return ProcessLine(scratch.WrittenSpan);
    }

    private ServerSentEvent? ProcessLine(ReadOnlySpan<byte> line)
    {
        _onActivity?.Invoke();
        if (line.IsEmpty)
        {
            if (_hasData && _data.WrittenCount > 0)
            {
                return new ServerSentEvent(
                    _lastEventId,
                    _eventType is { Length: > 0 } named ? named : DefaultEventType,
                    _data.WrittenMemory,
                    _retry);
            }
            _eventType = null;
            _data.Clear();
            _hasData = false;
            return null;
        }
        if (line[0] == (byte)':')
        {
            return null;
        }
        var colon = line.IndexOf((byte)':');
        var name = colon < 0 ? line : line[..colon];
        var value = colon < 0 ? ReadOnlySpan<byte>.Empty : line[(colon + 1)..];
        if (!value.IsEmpty && value[0] == (byte)' ')
        {
            value = value[1..];
        }
        if (name.SequenceEqual("data"u8))
        {
            if (_hasData)
            {
                _data.Write(LineFeed);
            }
            _data.Write(value);
            _hasData = true;
        }
        else if (name.SequenceEqual("id"u8))
        {
            if (!value.Contains((byte)0))
            {
                _lastEventId = Encoding.UTF8.GetString(value);
            }
        }
        else if (name.SequenceEqual("event"u8))
        {
            _eventType = EventTypeOf(value);
        }
        else if (name.SequenceEqual("retry"u8) && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var ms))
        {
            _retry = ms;
        }
        return null;
    }

    private static string EventTypeOf(ReadOnlySpan<byte> value) =>
        value switch
        {
            [] => string.Empty,
            _ when value.SequenceEqual("message"u8) => DefaultEventType,
            _ when value.SequenceEqual("insert"u8) => ChangeEventTypes.Insert,
            _ when value.SequenceEqual("update"u8) => ChangeEventTypes.Update,
            _ when value.SequenceEqual("delete"u8) => ChangeEventTypes.Delete,
            _ when value.SequenceEqual("overflow"u8) => ChangeEventTypes.Overflow,
            _ when value.SequenceEqual("shutdown"u8) => ChangeEventTypes.Shutdown,
            _ when value.SequenceEqual("revoked"u8) => ChangeEventTypes.Revoked,
            _ when value.SequenceEqual("closed"u8) => ChangeEventTypes.Closed,
            _ => Encoding.UTF8.GetString(value),
        };

    private static bool IsByteOrderMarkPrefix(ReadOnlySequence<byte> buffer)
    {
        Span<byte> head = stackalloc byte[3];
        var length = (int)Math.Min(buffer.Length, head.Length);
        buffer.Slice(0, length).CopyTo(head);
        return ByteOrderMark.StartsWith(head[..length]);
    }

    private static bool StartsWithByteOrderMark(ReadOnlySequence<byte> buffer)
    {
        if (buffer.Length < ByteOrderMark.Length)
        {
            return false;
        }
        Span<byte> head = stackalloc byte[3];
        buffer.Slice(0, head.Length).CopyTo(head);
        return head.SequenceEqual(ByteOrderMark);
    }

    public static ChangeParseOutcome ToChangeEvent(ServerSentEvent sse, ReadOnlySpan<byte> utf8Data, string? fallbackId)
    {
        ChangeEventWire? wire;
        try
        {
            wire = JsonSerializer.Deserialize(utf8Data, SdkWireJsonContext.Default.ChangeEventWire);
        }
        catch (JsonException ex)
        {
            return new ChangeParseFailed($"Event '{sse.EventType}' carried invalid JSON: {ex.Message}");
        }
        return ToChangeEvent(sse, wire, fallbackId);
    }

    private static ChangeParseOutcome ToChangeEvent(ServerSentEvent sse, ChangeEventWire? wire, string? fallbackId)
    {
        if (wire is null)
        {
            return new ChangeParseFailed($"Event '{sse.EventType}' carried a null payload.");
        }
        var eventType = sse.EventType is { Length: > 0 } named && named != DefaultEventType ? named : wire.EventType ?? DefaultEventType;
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
            return JsonSerializer.Deserialize(sse.DataUtf8.Span, SdkWireJsonContext.Default.ChangeEventWire)?.Reason is { Length: > 0 } reason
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
        var text = eventId.AsSpan();
        var last = text.LastIndexOf(':');
        if (last < 0)
        {
            return (0, 0);
        }
        var head = text[..last];
        var previous = head.LastIndexOf(':');
        var seqText = previous < 0 ? head : head[(previous + 1)..];
        if (!long.TryParse(seqText, NumberStyles.None, CultureInfo.InvariantCulture, out var seq)
            || !long.TryParse(text[(last + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var hlc))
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
