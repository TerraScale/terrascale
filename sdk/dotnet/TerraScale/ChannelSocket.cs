using System.Buffers;
using System.Net.WebSockets;
using System.Text.Json;

namespace TerraScale;

public sealed class ChannelSocket : IAsyncDisposable
{
    internal const string OpSubscribe = "subscribe";
    internal const string OpUnsubscribe = "unsubscribe";
    internal const string OpBroadcast = "broadcast";
    internal const string OpTrack = "track";
    internal const string OpUntrack = "untrack";

    private const int MaxPendingFrames = 256;

    internal static readonly JsonElement NullElement = JsonElement.Parse("null");

    internal static readonly ApiFailure ClosedFailure = new TransportFailure("The realtime connection is closed.") { Code = "socket_closed" };

    private readonly SdkTransport _transport;
    private readonly Uri? _uri;
    private readonly ApiFailure? _invalid;
    private readonly ChannelSocketOptions _options;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, ChannelState> _channels = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0);
    private readonly CancellationTokenSource _disposed = new();
    private static readonly HashSet<string> FatalCloseReasons = new(StringComparer.Ordinal)
    {
        "api_key_revoked",
        "session_revoked",
        "unauthorized",
        "forbidden",
        "insufficient_scope",
        "insufficient_role",
        "project_deleted",
        "database_deleted",
        "quota_exceeded",
    };

    private ClientWebSocket? _socket;
    private Task? _loop;
    private RealtimeStatus _status = RealtimeStatus.Idle;
    private int _retryAfterMs;
    private ApiFailure? _fatalClose;

    internal ChannelSocket(SdkTransport transport, string path, ChannelSocketOptions? options)
    {
        _transport = transport;
        _options = options ?? new ChannelSocketOptions();
        var builder = new UriBuilder(new Uri(transport.BaseAddress, path.TrimStart('/')));
        if (builder.Scheme == Uri.UriSchemeHttps)
        {
            builder.Scheme = "wss";
            builder.Port = builder.Uri.IsDefaultPort ? -1 : builder.Port;
        }
        else if (builder.Scheme == Uri.UriSchemeHttp)
        {
            builder.Scheme = "ws";
            builder.Port = builder.Uri.IsDefaultPort ? -1 : builder.Port;
        }
        if (builder.Scheme is "ws" or "wss")
        {
            _uri = builder.Uri;
        }
        else
        {
            _invalid = MessagingNames.Invalid("The client base address cannot be turned into a WebSocket URL.");
        }
    }

    public RealtimeStatus Status
    {
        get
        {
            lock (_gate)
            {
                return _status;
            }
        }
    }

    public bool IsClosed => _disposed.IsCancellationRequested;

    public ChannelSubscription Subscribe(string channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        var capacity = _options.SignalCapacity;
        if (_invalid is { } invalid)
        {
            return new ChannelSubscription(this, channel, null, invalid, capacity);
        }
        if (MessagingNames.Validate("channel", channel) is { } invalidName)
        {
            return new ChannelSubscription(this, channel, null, invalidName, capacity);
        }
        if (_disposed.IsCancellationRequested)
        {
            return new ChannelSubscription(this, channel, null, ClosedFailure, capacity);
        }
        ChannelSubscription view;
        bool created;
        lock (_gate)
        {
            created = !_channels.TryGetValue(channel, out var state);
            if (state is null)
            {
                state = new ChannelState(channel);
                _channels[channel] = state;
            }
            view = new ChannelSubscription(this, channel, state, null, capacity);
            state.Views.Add(view);
            _loop ??= Task.Run(RunAsync);
        }
        if (created)
        {
            _ = SendRawAsync(Frame(new ChannelFrameWire(OpSubscribe, channel)), CancellationToken.None).AsTask();
            _wake.Release();
        }
        return view;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed.IsCancellationRequested)
        {
            return;
        }
        await _disposed.CancelAsync().ConfigureAwait(false);
        _wake.Release();
        List<ChannelSubscription> views = [];
        lock (_gate)
        {
            foreach (var state in _channels.Values)
            {
                state.Ready.TrySetResult(ClosedFailure);
                views.AddRange(state.Views);
            }
            _channels.Clear();
        }
        foreach (var view in views)
        {
            view.Complete(ClosedFailure);
        }
        await CloseSocketAsync().ConfigureAwait(false);
        if (_loop is { } loop)
        {
            await loop.ConfigureAwait(false);
        }
        SetStatus(RealtimeStatus.Closed);
        _disposed.Dispose();
    }

    internal async ValueTask<ChannelSendOutcome> SendAsync(ChannelState state, ChannelFrameWire frame, CancellationToken cancellationToken)
    {
        byte[] bytes;
        try
        {
            bytes = Frame(frame);
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException or InvalidOperationException)
        {
            return MessagingNames.Invalid("Channel data must be a JSON value.");
        }
        if (bytes.Length > ChannelClient.MaxFrameBytes)
        {
            return (ApiFailure)new PayloadTooLarge("frame_too_large", $"Channel frames are limited to {ChannelClient.MaxFrameBytes} bytes.");
        }
        if (frame.Op == OpTrack)
        {
            state.Presence = frame.Data;
        }
        else if (frame.Op == OpUntrack)
        {
            state.Presence = null;
        }
        if (state.Subscribed && await SendRawAsync(bytes, cancellationToken).ConfigureAwait(false))
        {
            return new ChannelSent(state.Name, Queued: false);
        }
        if (frame.Op != OpBroadcast)
        {
            return new ChannelSent(state.Name, Queued: true);
        }
        lock (_gate)
        {
            if (state.Pending.Count >= MaxPendingFrames)
            {
                return (ApiFailure)new ValidationFailed("limit_exceeded", $"At most {MaxPendingFrames} broadcasts can wait for a channel subscription.");
            }
            state.Pending.Add(bytes);
        }
        return new ChannelSent(state.Name, Queued: true);
    }

    internal async ValueTask ReleaseAsync(ChannelState state, ChannelSubscription view)
    {
        bool last;
        lock (_gate)
        {
            state.Views.Remove(view);
            last = state.Views.Count == 0 && _channels.TryGetValue(state.Name, out var current) && ReferenceEquals(current, state);
            if (last)
            {
                _channels.Remove(state.Name);
            }
        }
        if (!last)
        {
            return;
        }
        state.Ready.TrySetResult(ClosedFailure);
        if (state.Subscribed)
        {
            await SendRawAsync(Frame(new ChannelFrameWire(OpUnsubscribe, state.Name)), CancellationToken.None).ConfigureAwait(false);
        }
        bool idle;
        lock (_gate)
        {
            idle = _channels.Count == 0;
        }
        if (idle)
        {
            await CloseSocketAsync().ConfigureAwait(false);
        }
    }

    private async Task RunAsync()
    {
        var attempt = 0;
        var token = _disposed.Token;
        while (!token.IsCancellationRequested)
        {
            if (!HasChannels())
            {
                SetStatus(RealtimeStatus.Idle);
                attempt = 0;
                try
                {
                    await _wake.WaitAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                continue;
            }
            SetStatus(attempt == 0 ? RealtimeStatus.Connecting : RealtimeStatus.Reconnecting);
            var opened = await OpenAsync(token).ConfigureAwait(false);
            if (opened is { } socket)
            {
                attempt = 0;
                SetStatus(RealtimeStatus.Open);
                await SubscribeAllAsync(token).ConfigureAwait(false);
                await ReceiveLoopAsync(socket, token).ConfigureAwait(false);
                lock (_gate)
                {
                    if (ReferenceEquals(_socket, socket))
                    {
                        _socket = null;
                    }
                }
                socket.Dispose();
                ResetChannels();
                if (token.IsCancellationRequested || !HasChannels())
                {
                    continue;
                }
                if (Interlocked.Exchange(ref _fatalClose, null) is { } fatal)
                {
                    FailAll(fatal);
                    SetStatus(RealtimeStatus.Closed);
                    return;
                }
            }
            if (_options.MaxReconnectAttempts is { } max && attempt >= max)
            {
                FailAll(new TransportFailure("The realtime connection closed and will not reconnect.") { Code = "socket_closed" });
                SetStatus(RealtimeStatus.Closed);
                attempt = 0;
                continue;
            }
            SetStatus(RealtimeStatus.Reconnecting);
            try
            {
                var hinted = Interlocked.Exchange(ref _retryAfterMs, 0);
                var delay = hinted > 0 ? TimeSpan.FromMilliseconds(Math.Min(hinted, 60_000)) : ReconnectDelay(attempt++);
                await Task.Delay(delay, _transport.TimeProvider, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task<ClientWebSocket?> OpenAsync(CancellationToken cancellationToken)
    {
        var socket = new ClientWebSocket();
        var session = _transport.Session;
        var hasAuthorization = false;
        foreach (var (name, value) in session.Headers)
        {
            hasAuthorization |= string.Equals(name, "Authorization", StringComparison.OrdinalIgnoreCase);
            socket.Options.SetRequestHeader(name, value);
        }
        if (!hasAuthorization)
        {
            string? token = session.Token is { Length: > 0 } direct ? direct : null;
            if (token is null && session.Tokens is { } tokens)
            {
                switch (await tokens.GetAsync(cancellationToken).ConfigureAwait(false))
                {
                    case SdkBearer bearer:
                        token = bearer.Token;
                        break;
                    case TransportFailure failure:
                        Broadcast(failure);
                        socket.Dispose();
                        return null;
                }
            }
            if (token is not null)
            {
                socket.Options.SetRequestHeader("Authorization", $"Bearer {token}");
            }
        }
        try
        {
            await socket.ConnectAsync(_uri!, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is WebSocketException or HttpRequestException or OperationCanceledException or IOException)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                Broadcast(new TransportFailure($"The realtime connection failed: {exception.Message}"));
            }
            socket.Dispose();
            return null;
        }
        lock (_gate)
        {
            _socket = socket;
        }
        return socket;
    }

    private async Task SubscribeAllAsync(CancellationToken cancellationToken)
    {
        string[] names;
        lock (_gate)
        {
            names = [.. _channels.Keys];
        }
        foreach (var name in names)
        {
            await SendRawAsync(Frame(new ChannelFrameWire(OpSubscribe, name)), cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new ArrayBufferWriter<byte>(4096);
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                buffer.ResetWrittenCount();
                ValueWebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer.GetMemory(4096), cancellationToken).ConfigureAwait(false);
                    buffer.Advance(result.Count);
                    if (buffer.WrittenCount > ChannelClient.MaxFrameBytes * 4)
                    {
                        return;
                    }
                }
                while (!result.EndOfMessage && result.MessageType != WebSocketMessageType.Close);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    if (socket.CloseStatusDescription is { Length: > 0 } reason && FatalCloseReasons.Contains(reason))
                    {
                        Interlocked.CompareExchange(ref _fatalClose, FrameFailure(new ChannelFrameWire("error", string.Empty, Code: reason, Message: $"The connection was closed: {reason}.")), null);
                    }
                    return;
                }
                if (result.MessageType == WebSocketMessageType.Text)
                {
                    Dispatch(buffer.WrittenSpan);
                }
            }
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
        {
            return;
        }
    }

    private void Dispatch(ReadOnlySpan<byte> utf8)
    {
        ChannelFrameWire? frame;
        try
        {
            frame = JsonSerializer.Deserialize(utf8, SdkWireJsonContext.Default.ChannelFrameWire);
        }
        catch (JsonException)
        {
            return;
        }
        if (frame is null)
        {
            return;
        }
        ChannelState? state;
        ChannelSubscription[] views;
        lock (_gate)
        {
            _channels.TryGetValue(frame.Channel ?? string.Empty, out state);
            views = state is null ? [] : [.. state.Views];
        }
        switch (frame.Op)
        {
            case "subscribed" when state is not null:
                OnSubscribed(state, views);
                break;
            case "unsubscribed" when state is not null:
                state.Subscribed = false;
                break;
            case "broadcast" when state is not null && frame.Event is { } eventName:
                var message = new ChannelEvent(state.Name, eventName, frame.Data?.Clone() ?? NullElement);
                foreach (var view in views)
                {
                    view.Emit(message);
                }
                break;
            case "presence" when state is not null:
                state.Members = Members(frame.Data);
                var presence = new ChannelPresence(state.Name, state.Members);
                foreach (var view in views)
                {
                    view.Emit(presence);
                }
                break;
            case "error":
                TryCaptureRetryHint(utf8);
                var failure = FrameFailure(frame);
                if (state is null)
                {
                    if (frame.Code is { Length: > 0 } errCode && FatalCloseReasons.Contains(errCode))
                    {
                        Interlocked.CompareExchange(ref _fatalClose, failure, null);
                    }
                    Broadcast(failure);
                    break;
                }
                if (!state.Subscribed)
                {
                    state.Ready.TrySetResult(failure);
                }
                foreach (var view in views)
                {
                    view.Emit(failure);
                }
                break;
        }
    }

    private void OnSubscribed(ChannelState state, ChannelSubscription[] views)
    {
        state.Subscribed = true;
        state.Ready.TrySetResult(new ChannelSubscribed(state.Name));
        byte[][] pending;
        lock (_gate)
        {
            pending = [.. state.Pending];
            state.Pending.Clear();
        }
        var presence = state.Presence;
        _ = Task.Run(async () =>
        {
            if (presence is { } data)
            {
                await SendRawAsync(Frame(new ChannelFrameWire(OpTrack, state.Name, Data: data)), CancellationToken.None).ConfigureAwait(false);
            }
            foreach (var bytes in pending)
            {
                await SendRawAsync(bytes, CancellationToken.None).ConfigureAwait(false);
            }
        });
        var subscribed = new ChannelSubscribed(state.Name);
        foreach (var view in views)
        {
            view.Emit(subscribed);
        }
    }

    private async ValueTask<bool> SendRawAsync(byte[] bytes, CancellationToken cancellationToken)
    {
        ClientWebSocket? socket;
        lock (_gate)
        {
            socket = _socket;
        }
        if (socket is null || socket.State != WebSocketState.Open)
        {
            return false;
        }
        try
        {
            await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException)
        {
            return false;
        }
        try
        {
            await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
        {
            return false;
        }
        finally
        {
            _sendGate.Release();
        }
    }

    private async Task CloseSocketAsync()
    {
        ClientWebSocket? socket;
        lock (_gate)
        {
            socket = _socket;
            _socket = null;
        }
        if (socket is null)
        {
            return;
        }
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2), _transport.TimeProvider);
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "closed", timeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
        {
            socket.Abort();
        }
        ResetChannels();
    }

    private void ResetChannels()
    {
        lock (_gate)
        {
            foreach (var state in _channels.Values)
            {
                if (state.Subscribed)
                {
                    state.Subscribed = false;
                    state.Ready = ChannelState.NewReady();
                }
            }
        }
    }

    private void FailAll(ApiFailure failure)
    {
        lock (_gate)
        {
            foreach (var state in _channels.Values)
            {
                state.Ready.TrySetResult(failure);
                state.Ready = ChannelState.NewReady();
            }
        }
        Broadcast(failure);
    }

    private void Broadcast(ApiFailure failure)
    {
        ChannelSubscription[] views;
        lock (_gate)
        {
            views = [.. _channels.Values.SelectMany(static state => state.Views)];
        }
        foreach (var view in views)
        {
            view.Emit(failure);
        }
    }

    private bool HasChannels()
    {
        lock (_gate)
        {
            return _channels.Count > 0;
        }
    }

    private void SetStatus(RealtimeStatus status)
    {
        lock (_gate)
        {
            if (_status == status)
            {
                return;
            }
            _status = status;
        }
        _options.OnStatus?.Invoke(status);
    }

    private TimeSpan ReconnectDelay(int attempt)
    {
        var min = _options.MinReconnectDelay > TimeSpan.FromMilliseconds(50) ? _options.MinReconnectDelay : TimeSpan.FromMilliseconds(50);
        var max = _options.MaxReconnectDelay > min ? _options.MaxReconnectDelay : min;
        var scaled = min * Math.Pow(2, Math.Min(attempt, 16));
        var capped = scaled > max ? max : scaled;
        return capped / 2 + capped / 2 * Random.Shared.NextDouble();
    }

    private void TryCaptureRetryHint(ReadOnlySpan<byte> utf8)
    {
        try
        {
            using var doc = JsonDocument.Parse(utf8.ToArray());
            if (doc.RootElement.TryGetProperty("retryAfterMs", out var value) && value.TryGetInt32(out var ms) && ms > 0)
            {
                Interlocked.Exchange(ref _retryAfterMs, Math.Min(ms, 60_000));
            }
        }
        catch (JsonException)
        {
        }
    }

    private static byte[] Frame(ChannelFrameWire frame) => JsonSerializer.SerializeToUtf8Bytes(frame, SdkWireJsonContext.Default.ChannelFrameWire);

    private static IReadOnlyList<ChannelPresenceMember> Members(JsonElement? data)
    {
        if (data is not { ValueKind: JsonValueKind.Array } array)
        {
            return [];
        }
        try
        {
            return array.Deserialize(SdkWireJsonContext.Default.IReadOnlyListChannelPresenceMember) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static ApiFailure FrameFailure(ChannelFrameWire frame)
    {
        var code = frame.Code is { Length: > 0 } value ? value : "server_error";
        var message = frame.Message ?? "The realtime server reported an error.";
        return code switch
        {
            ApiErrorCodes.Unauthorized => new Unauthorized(code, message),
            ApiErrorCodes.Forbidden or "insufficient_scope" or "insufficient_role" => new Forbidden(code, message),
            ApiErrorCodes.ValidationError or ApiErrorCodes.InvalidName => new ValidationFailed(code, message),
            "frame_too_large" or "payload_too_large" => new PayloadTooLarge(code, message),
            "rate_limited" => new RateLimited(code, message, null),
            _ => new UnexpectedResponse(0, code, message),
        };
    }
}
