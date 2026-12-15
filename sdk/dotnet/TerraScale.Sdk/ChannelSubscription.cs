using System.Text.Json;
using System.Threading.Channels;

namespace TerraScale.Sdk;

public sealed record ChannelSubscribed(string Channel);

public sealed record ChannelPresence(string Channel, IReadOnlyList<ChannelPresenceMember> Members);

public sealed record ChannelSent(string Channel, bool Queued);

public readonly union ChannelSignal(ChannelEvent, ChannelPresence, ChannelSubscribed, ApiFailure);

public readonly union ChannelSubscribeOutcome(ChannelSubscribed, ApiFailure) : ISdkOutcome<ChannelSubscribeOutcome>
{
    static ChannelSubscribeOutcome ISdkOutcome<ChannelSubscribeOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ChannelSendOutcome(ChannelSent, ApiFailure) : ISdkOutcome<ChannelSendOutcome>
{
    static ChannelSendOutcome ISdkOutcome<ChannelSendOutcome>.FromFailure(ApiFailure failure) => failure;
}

public enum RealtimeStatus
{
    Idle,
    Connecting,
    Open,
    Reconnecting,
    Closed,
}

public sealed record ChannelSocketOptions
{
    public TimeSpan MinReconnectDelay { get; init; } = TimeSpan.FromMilliseconds(500);

    public TimeSpan MaxReconnectDelay { get; init; } = TimeSpan.FromSeconds(30);

    public int? MaxReconnectAttempts { get; init; }

    public int SignalCapacity { get; init; } = 1024;

    public Action<RealtimeStatus>? OnStatus { get; init; }
}

internal sealed class ChannelState(string name)
{
    public string Name { get; } = name;

    public List<ChannelSubscription> Views { get; } = [];

    public List<byte[]> Pending { get; } = [];

    public JsonElement? Presence { get; set; }

    public IReadOnlyList<ChannelPresenceMember> Members { get; set; } = [];

    public bool Subscribed { get; set; }

    public TaskCompletionSource<ChannelSubscribeOutcome> Ready { get; set; } = NewReady();

    public static TaskCompletionSource<ChannelSubscribeOutcome> NewReady() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public sealed class ChannelSubscription : IAsyncDisposable
{
    private readonly ChannelSocket _socket;
    private readonly ChannelState? _state;
    private readonly ApiFailure? _closed;
    private readonly Channel<ChannelSignal> _signals;
    private int _released;

    internal ChannelSubscription(ChannelSocket socket, string name, ChannelState? state, ApiFailure? closed, int capacity)
    {
        _socket = socket;
        Name = name;
        _state = state;
        _closed = closed;
        _signals = Channel.CreateBounded<ChannelSignal>(new BoundedChannelOptions(Math.Max(1, capacity))
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = false,
            SingleWriter = false,
        });
        if (closed is { } failure)
        {
            _signals.Writer.TryWrite(failure);
            _signals.Writer.TryComplete();
            _released = 1;
        }
    }

    public string Name { get; }

    public bool IsSubscribed => _state is { Subscribed: true } && Volatile.Read(ref _released) == 0;

    public IReadOnlyList<ChannelPresenceMember> Presence => _state?.Members ?? [];

    public ChannelReader<ChannelSignal> Signals => _signals.Reader;

    public IAsyncEnumerable<ChannelSignal> ReadAllAsync(CancellationToken cancellationToken = default) => _signals.Reader.ReadAllAsync(cancellationToken);

    public async Task<ChannelSubscribeOutcome> WaitSubscribedAsync(CancellationToken cancellationToken = default)
    {
        if (_state is null)
        {
            return _closed ?? ChannelSocket.ClosedFailure;
        }
        if (Volatile.Read(ref _released) != 0)
        {
            return ChannelSocket.ClosedFailure;
        }
        if (_state.Subscribed)
        {
            return new ChannelSubscribed(Name);
        }
        return await _state.Ready.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<ChannelSendOutcome> BroadcastAsync(string eventName, JsonElement data, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(eventName))
        {
            return ValueTask.FromResult<ChannelSendOutcome>(MessagingNames.Invalid("Channel event name must not be empty."));
        }
        return Send(new ChannelFrameWire(
            ChannelSocket.OpBroadcast,
            Name,
            eventName,
            data.ValueKind == JsonValueKind.Undefined ? ChannelSocket.NullElement : data), cancellationToken);
    }

    public ValueTask<ChannelSendOutcome> TrackAsync(JsonElement data, CancellationToken cancellationToken = default) =>
        Send(new ChannelFrameWire(ChannelSocket.OpTrack, Name, Data: data.ValueKind == JsonValueKind.Undefined ? ChannelSocket.NullElement : data), cancellationToken);

    public ValueTask<ChannelSendOutcome> UntrackAsync(CancellationToken cancellationToken = default) =>
        Send(new ChannelFrameWire(ChannelSocket.OpUntrack, Name), cancellationToken);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _released, 1) != 0 || _state is null)
        {
            return;
        }
        _signals.Writer.TryComplete();
        await _socket.ReleaseAsync(_state, this).ConfigureAwait(false);
    }

    internal void Emit(ChannelSignal signal) => _signals.Writer.TryWrite(signal);

    internal void Complete(ApiFailure? failure)
    {
        if (Interlocked.Exchange(ref _released, 1) != 0)
        {
            return;
        }
        if (failure is { } error)
        {
            _signals.Writer.TryWrite(error);
        }
        _signals.Writer.TryComplete();
    }

    private ValueTask<ChannelSendOutcome> Send(ChannelFrameWire frame, CancellationToken cancellationToken)
    {
        if (_state is null || Volatile.Read(ref _released) != 0)
        {
            return ValueTask.FromResult<ChannelSendOutcome>(_closed ?? ChannelSocket.ClosedFailure);
        }
        return _socket.SendAsync(_state, frame, cancellationToken);
    }
}
