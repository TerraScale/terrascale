using System.Buffers;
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

internal readonly record struct SseEventTooLarge(int LimitBytes);

internal readonly union SseReadOutcome(ServerSentEvent, SseStreamEnded, SseEventTooLarge, TransportFailure);

internal readonly record struct ChangeParseFailed(string Message);

internal readonly union ChangeParseOutcome(CollectionChangeEvent, ChangeParseFailed);

internal sealed class ServerSentEventReader : IDisposable
{
    public const int DefaultMaxEventBytes = SubscribeOptions.DefaultMaxEventBytes;

    public const int MinimumEventBytes = SubscribeOptions.MinimumMaxEventBytes;

    private const byte LineFeed = (byte)'\n';

    private const byte CarriageReturn = (byte)'\r';

    private const string DefaultEventType = "message";

    private const int InitialBufferSize = 32 * 1024;

    private const int MinimumReadSize = 4 * 1024;

    private readonly Stream _stream;
    private readonly Action? _onActivity;
    private readonly int _maxEventBytes;
    private readonly PooledBufferWriter _data = new();
    private byte[] _buffer = ArrayPool<byte>.Shared.Rent(InitialBufferSize);
    private int _start;
    private int _end;
    private int _scanned;
    private string? _eventType;
    private bool _hasData;
    private bool _bomChecked;
    private bool _skipLineFeed;
    private bool _completed;
    private bool _disposed;
    private bool _lineSeen;
    private bool _overflow;
    private int? _retry;
    private string? _lastEventId;
    private string? _idBuffer;

    public ServerSentEventReader(Stream stream, Action? onActivity = null, int maxEventBytes = DefaultMaxEventBytes)
    {
        ArgumentNullException.ThrowIfNull(stream);
        _stream = stream;
        _onActivity = onActivity;
        _maxEventBytes = Math.Max(maxEventBytes, MinimumEventBytes);
    }

    public string? LastEventId => _lastEventId;

    private static ReadOnlySpan<byte> ByteOrderMark => [0xEF, 0xBB, 0xBF];

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _stream.Dispose();
        _data.Dispose();
        var buffer = _buffer;
        _buffer = [];
        if (buffer.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public ValueTask<SseReadOutcome> NextAsync(CancellationToken cancellationToken)
    {
        if (_disposed)
        {
            return new(new SseStreamEnded("disposed"));
        }
        _eventType = null;
        _data.Clear();
        _hasData = false;
        _overflow = false;
        if (cancellationToken.IsCancellationRequested)
        {
            return new(new SseStreamEnded("cancelled"));
        }
        return DrainBuffered() is { } ready ? new(ready) : ReadMoreAsync(cancellationToken);
    }

    private async ValueTask<SseReadOutcome> ReadMoreAsync(CancellationToken cancellationToken)
    {
        while (!_completed)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return new SseStreamEnded("cancelled");
            }
            if (!PrepareSpace())
            {
                return new SseEventTooLarge(_maxEventBytes);
            }
            int read;
            try
            {
                read = await _stream.ReadAsync(_buffer.AsMemory(_end), cancellationToken).ConfigureAwait(false);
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
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return new TransportFailure($"The response stream failed: {ex.GetType().Name}: {ex.Message}") { Code = ApiErrorCodes.CallbackPanicked };
            }
            if (read <= 0)
            {
                _completed = true;
            }
            else
            {
                _end += read;
            }
            if (DrainBuffered() is { } ready)
            {
                return ready;
            }
        }
        if (_start < _end)
        {
            var tail = _buffer.AsSpan(_start, _end - _start);
            _start = _end;
            _ = ProcessLine(tail);
        }
        return new SseStreamEnded("end_of_stream");
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private bool PrepareSpace()
    {
        if (_start == _end)
        {
            _start = 0;
            _end = 0;
            _scanned = 0;
        }
        if (_buffer.Length - _end >= MinimumReadSize)
        {
            return true;
        }
        var pending = _end - _start;
        if (pending > _maxEventBytes)
        {
            return false;
        }
        if (pending + MinimumReadSize > _buffer.Length)
        {
            var needed = (int)Math.Min(Math.Max((long)_buffer.Length * 2, pending + MinimumReadSize), Math.Min((long)_maxEventBytes + MinimumReadSize, Array.MaxLength));
            var rented = ArrayPool<byte>.Shared.Rent(needed);
            _buffer.AsSpan(_start, pending).CopyTo(rented);
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = rented;
        }
        else if (_start > 0)
        {
            _buffer.AsSpan(_start, pending).CopyTo(_buffer);
        }
        _scanned = Math.Max(_scanned - _start, 0);
        _start = 0;
        _end = pending;
        return true;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private SseReadOutcome? DrainBuffered()
    {
        _lineSeen = false;
        var ready = DrainLines();
        if (_lineSeen)
        {
            _onActivity?.Invoke();
        }
        return ready;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private SseReadOutcome? DrainLines()
    {
        if (!_bomChecked && !CheckByteOrderMark())
        {
            return null;
        }
        var buffer = _buffer;
        while (_start < _end)
        {
            if (_skipLineFeed)
            {
                _skipLineFeed = false;
                if (buffer[_start] == LineFeed)
                {
                    _start++;
                    continue;
                }
            }
            var from = Math.Max(_scanned, _start);
            var index = buffer.AsSpan(from, _end - from).IndexOfAny(CarriageReturn, LineFeed);
            if (index < 0)
            {
                _scanned = _end;
                return null;
            }
            var end = from + index;
            var next = end + 1;
            if (buffer[end] == CarriageReturn)
            {
                if (next == _end)
                {
                    _skipLineFeed = true;
                }
                else if (buffer[next] == LineFeed)
                {
                    next++;
                }
            }
            var line = buffer.AsSpan(_start, end - _start);
            _start = next;
            _lineSeen = true;
            if (ProcessLine(line) is { } dispatched)
            {
                return (SseReadOutcome?)dispatched;
            }
            if (_overflow)
            {
                return (SseReadOutcome?)new SseEventTooLarge(_maxEventBytes);
            }
        }
        return null;
    }

    private bool CheckByteOrderMark()
    {
        var available = _buffer.AsSpan(_start, _end - _start);
        if (!_completed && available.Length < ByteOrderMark.Length && ByteOrderMark.StartsWith(available))
        {
            return false;
        }
        _bomChecked = true;
        if (available.StartsWith(ByteOrderMark))
        {
            _start += ByteOrderMark.Length;
        }
        return true;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private ServerSentEvent? ProcessLine(ReadOnlySpan<byte> line)
    {
        if (line.IsEmpty)
        {
            _lastEventId = _idBuffer;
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
        if (line.StartsWith("data:"u8))
        {
            var payload = line[5..];
            if (!payload.IsEmpty && payload[0] == (byte)' ')
            {
                payload = payload[1..];
            }
            var separator = _hasData ? 1 : 0;
            if (_data.WrittenCount + separator + payload.Length > _maxEventBytes)
            {
                _overflow = true;
                return null;
            }
            if (_hasData)
            {
                _data.Write(LineFeed);
            }
            _data.Write(payload);
            _hasData = true;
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
            var separator = _hasData ? 1 : 0;
            if (_data.WrittenCount + separator + value.Length > _maxEventBytes)
            {
                _overflow = true;
                return null;
            }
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
                _idBuffer = Encoding.UTF8.GetString(value);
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

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private static string EventTypeOf(ReadOnlySpan<byte> value) =>
        value switch
        {
            [] => string.Empty,
            _ when value.SequenceEqual("message"u8) => DefaultEventType,
            _ when value.SequenceEqual("live"u8) => LiveWire.LiveEvent,
            _ when value.SequenceEqual("error"u8) => LiveWire.ErrorEvent,
            _ when value.SequenceEqual("insert"u8) => ChangeEventTypes.Insert,
            _ when value.SequenceEqual("update"u8) => ChangeEventTypes.Update,
            _ when value.SequenceEqual("delete"u8) => ChangeEventTypes.Delete,
            _ when value.SequenceEqual("overflow"u8) => ChangeEventTypes.Overflow,
            _ when value.SequenceEqual("shutdown"u8) => ChangeEventTypes.Shutdown,
            _ when value.SequenceEqual("revoked"u8) => ChangeEventTypes.Revoked,
            _ when value.SequenceEqual("closed"u8) => ChangeEventTypes.Closed,
            _ => Encoding.UTF8.GetString(value),
        };

    public static string TooLargeMessage(int limitBytes, string option) =>
        string.Create(CultureInfo.InvariantCulture, $"A server-sent event exceeded the {limitBytes}-byte limit, so the stream reconnects with backoff. Raise {option} to accept larger events.");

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

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    internal static ChangeParseOutcome ToChangeEvent(ServerSentEvent sse, ChangeEventWire? wire, string? fallbackId)
    {
        if (wire is null)
        {
            return new ChangeParseFailed($"Event '{sse.EventType}' carried a null payload.");
        }
        var eventType = sse.EventType is { Length: > 0 } named && named != DefaultEventType ? named : wire.EventType ?? DefaultEventType;
        var overflow = string.Equals(eventType, ChangeEventTypes.Overflow, StringComparison.Ordinal);
        var eventId = (overflow ? wire.LastEventId ?? sse.Id : sse.Id) ?? fallbackId ?? string.Empty;
        var seq = wire.Seq;
        var hlc = wire.Hlc;
        if (seq == 0 || hlc == 0)
        {
            var (idSeq, idHlc) = ParseEventId(eventId);
            if (seq == 0)
            {
                seq = idSeq;
            }
            if (hlc == 0)
            {
                hlc = idHlc;
            }
        }
        return new CollectionChangeEvent(
            eventId,
            seq,
            hlc,
            wire.OpId ?? string.Empty,
            wire.OriginNode ?? string.Empty,
            eventType,
            wire.Database ?? string.Empty,
            wire.Collection ?? string.Empty,
            wire.DocumentId ?? string.Empty,
            wire.Document is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } document ? document : null,
            wire.Timestamp ?? DateTimeOffset.MinValue,
            overflow ? wire.Reason ?? string.Empty : null)
        {
            DocumentOmitted = wire.DocumentOmitted is { Length: > 0 } omitted ? omitted : null,
        };
    }

    public static ValidationFailed? EventLimitFailure(int maxEventBytes, string option) =>
        maxEventBytes >= MinimumEventBytes
            ? null
            : new ValidationFailed(
                ApiErrorCodes.ValidationError,
                string.Create(CultureInfo.InvariantCulture, $"{option} must be at least {MinimumEventBytes} (the server's minimum maxEventBytes); got {maxEventBytes}."));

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

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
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
    private static readonly TimeSpan MinimumRearm = TimeSpan.FromMilliseconds(1);

    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _target;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _timeout;
    private readonly ITimer? _timer;
    private long _lastActivity;
    private bool _fired;
    private bool _disposed;

    public IdleWatchdog(TimeProvider timeProvider, TimeSpan timeout, CancellationTokenSource target)
    {
        _target = target;
        _timeProvider = timeProvider;
        _timeout = timeout;
        _lastActivity = timeProvider.GetTimestamp();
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

    public long LastActivity => Volatile.Read(ref _lastActivity);

    public void Touch() => Volatile.Write(ref _lastActivity, _timeProvider.GetTimestamp());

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
            var idle = _timeProvider.GetElapsedTime(Volatile.Read(ref _lastActivity));
            if (idle < _timeout)
            {
                var remaining = _timeout - idle;
                _timer!.Change(remaining < MinimumRearm ? MinimumRearm : remaining, Timeout.InfiniteTimeSpan);
                return;
            }
            _fired = true;
            _ = _target.CancelAsync();
        }
    }
}
