using System.Buffers;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Channels;

public sealed record ChannelCloseReason(WebSocketCloseStatus Status, string Code, string Message);

public sealed partial class ChannelConnection : IDisposable
{
    private const int ChunkBytes = 4_096;

    private const string SlowConsumer = "slow_consumer";

    private readonly WebSocket _socket;
    private readonly ChannelHub _hub;
    private readonly ChannelsConfig _config;
    private readonly Func<CancellationToken, ValueTask<ChannelCloseReason?>> _reauthorize;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Channel<byte[]> _outbound;
    private readonly Channel<bool> _reauthSignal = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
    });
    private readonly HashSet<string> _channels = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _cts = new();
    private ChannelCloseReason? _close;
    private double _tokens;
    private long _lastRefill;

    public ChannelConnection(
        WebSocket socket,
        ChannelHub hub,
        ChannelScope scope,
        Func<CancellationToken, ValueTask<ChannelCloseReason?>> reauthorize,
        TimeProvider time,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(socket);
        ArgumentNullException.ThrowIfNull(hub);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(reauthorize);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _socket = socket;
        _hub = hub;
        _config = hub.Config;
        _reauthorize = reauthorize;
        _time = time;
        _logger = logger;
        Scope = scope;
        _outbound = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(_config.SendQueueFrames)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });
        _tokens = _config.InboundBurst;
        _lastRefill = time.GetTimestamp();
    }

    public string Id { get; } = Ulid.NewUlid().ToString().ToLowerInvariant();

    public ChannelScope Scope { get; }

    public bool TryEnqueue(byte[] frame)
    {
        if (_outbound.Writer.TryWrite(frame))
        {
            return true;
        }

        Terminate(new ChannelCloseReason(WebSocketCloseStatus.PolicyViolation, SlowConsumer, "The connection fell too far behind and was closed."));
        return false;
    }

    public void RequestReauthorize() => _reauthSignal.Writer.TryWrite(true);

    public void Terminate(ChannelCloseReason reason)
    {
        ArgumentNullException.ThrowIfNull(reason);
        if (Interlocked.CompareExchange(ref _close, reason, null) is not null)
        {
            return;
        }

        _outbound.Writer.TryComplete();
        if (reason.Code == SlowConsumer)
        {
            _socket.Abort();
        }
    }

    public async Task RunAsync(CancellationToken requestAborted)
    {
        using var shutdown = _hub.Stopping.Register(
            static state => ((ChannelConnection)state!).Terminate(new ChannelCloseReason(WebSocketCloseStatus.EndpointUnavailable, "server_shutting_down", "The server is shutting down.")),
            this);
        var reader = ReadLoopAsync(requestAborted);
        var writer = WriteLoopAsync(requestAborted);
        var reauth = ReauthorizeLoopAsync(_cts.Token);
        try
        {
            await Task.WhenAny(reader, writer).ConfigureAwait(false);
            if (!reader.IsCompleted
                && await Task.WhenAny(reader, Task.Delay(_config.CloseTimeout, _time, requestAborted)).ConfigureAwait(false) != reader)
            {
                _socket.Abort();
            }

            await reader.ConfigureAwait(false);
        }
        finally
        {
            Terminate(new ChannelCloseReason(WebSocketCloseStatus.NormalClosure, "closed", "Closed."));
            foreach (var channel in _channels)
            {
                _hub.Unsubscribe(this, channel);
            }

            _channels.Clear();
            if (await Task.WhenAny(writer, Task.Delay(_config.CloseTimeout, _time, CancellationToken.None)).ConfigureAwait(false) != writer)
            {
                _socket.Abort();
            }

            await writer.ConfigureAwait(false);
            await _cts.CancelAsync().ConfigureAwait(false);
            await reauth.ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        _cts.Dispose();
    }

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await ReadMessagesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            LogConnectionFailed(_logger, ex);
            Terminate(new ChannelCloseReason(WebSocketCloseStatus.InternalServerError, "internal_error", "The connection failed."));
        }
    }

    private async Task ReadMessagesAsync(CancellationToken cancellationToken)
    {
        var chunk = ArrayPool<byte>.Shared.Rent(ChunkBytes);
        try
        {
            while (_socket.State is WebSocketState.Open or WebSocketState.CloseSent && !cancellationToken.IsCancellationRequested)
            {
                var first = await _socket.ReceiveAsync(chunk.AsMemory(0, ChunkBytes), cancellationToken).ConfigureAwait(false);
                if (first.MessageType == WebSocketMessageType.Close)
                {
                    Terminate(new ChannelCloseReason(WebSocketCloseStatus.NormalClosure, "closed", "Closed by client."));
                    return;
                }

                if (first.EndOfMessage)
                {
                    if (!Accept(first.MessageType))
                    {
                        return;
                    }

                    Handle(chunk.AsSpan(0, first.Count));
                    continue;
                }

                if (!await ReadLargeAsync(chunk, first, cancellationToken).ConfigureAwait(false))
                {
                    return;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    private async Task<bool> ReadLargeAsync(byte[] chunk, ValueWebSocketReceiveResult first, CancellationToken cancellationToken)
    {
        var max = _config.MaxFrameBytes;
        var buffer = ArrayPool<byte>.Shared.Rent(max);
        try
        {
            chunk.AsSpan(0, first.Count).CopyTo(buffer);
            var length = first.Count;
            var result = first;
            while (!result.EndOfMessage)
            {
                if (length >= max)
                {
                    Terminate(new ChannelCloseReason(WebSocketCloseStatus.MessageTooBig, "frame_too_large", $"Messages are limited to {max} bytes."));
                    return false;
                }

                result = await _socket.ReceiveAsync(buffer.AsMemory(length, max - length), cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    Terminate(new ChannelCloseReason(WebSocketCloseStatus.NormalClosure, "closed", "Closed by client."));
                    return false;
                }

                length += result.Count;
            }

            if (!Accept(first.MessageType))
            {
                return false;
            }

            Handle(buffer.AsSpan(0, length));
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private bool Accept(WebSocketMessageType type)
    {
        if (type == WebSocketMessageType.Text)
        {
            return true;
        }

        Terminate(new ChannelCloseReason(WebSocketCloseStatus.InvalidMessageType, "invalid_message", "Only JSON text messages are accepted."));
        return false;
    }

    private bool TakeToken()
    {
        var now = _time.GetTimestamp();
        var elapsed = (now - _lastRefill) / (double)_time.TimestampFrequency;
        _lastRefill = now;
        _tokens = Math.Min(_config.InboundBurst, _tokens + (elapsed * _config.InboundMessagesPerSecond));
        if (_tokens < 1)
        {
            return false;
        }

        _tokens -= 1;
        return true;
    }

    private void Handle(ReadOnlySpan<byte> payload)
    {
        ChannelClientMessage? message;
        try
        {
            message = JsonSerializer.Deserialize<ChannelClientMessage>(payload, ServerJson.Options);
        }
        catch (JsonException)
        {
            message = null;
        }

        if (Volatile.Read(ref _close) is not null)
        {
            return;
        }

        if (message is null)
        {
            Error(string.Empty, "invalid_message", "Messages must be JSON objects with op and channel.");
            return;
        }

        var channel = message.Channel ?? string.Empty;
        if (!TakeToken())
        {
            Error(channel, "rate_limited", $"Send at most {_config.InboundMessagesPerSecond} messages per second.");
            return;
        }

        if (!ChannelNames.IsValid(message.Channel))
        {
            Error(channel, "invalid_channel", "Channel names are 1 to 96 letters, digits, underscores, colons or hyphens.");
            return;
        }

        switch (message.Op)
        {
            case ChannelOps.Subscribe:
                Subscribe(channel);
                break;
            case ChannelOps.Unsubscribe:
                if (_channels.Remove(channel))
                {
                    _hub.Unsubscribe(this, channel);
                }

                TryEnqueue(ChannelHub.Serialize(new ChannelServerFrame(ChannelOps.Unsubscribed, channel)));
                break;
            case ChannelOps.Broadcast:
                Broadcast(channel, message);
                break;
            case ChannelOps.Track:
                Track(channel, message.Data);
                break;
            case ChannelOps.Untrack:
                if (_channels.Contains(channel))
                {
                    _hub.Untrack(this, channel);
                }

                break;
            default:
                Error(channel, "invalid_op", "op must be subscribe, unsubscribe, broadcast, track or untrack.");
                break;
        }
    }

    private void Subscribe(string channel)
    {
        if (!_channels.Contains(channel) && _channels.Count >= _config.MaxSubscriptionsPerConnection)
        {
            Error(channel, "subscription_limit", $"A connection may subscribe to at most {_config.MaxSubscriptionsPerConnection} channels.");
            return;
        }

        if (_hub.Subscribe(this, channel) is { } refused)
        {
            Error(channel, refused.Code, refused.Message);
            return;
        }

        _channels.Add(channel);
    }

    private void Broadcast(string channel, ChannelClientMessage message)
    {
        if (!_channels.Contains(channel))
        {
            Error(channel, "not_subscribed", $"Subscribe to '{channel}' before broadcasting.");
            return;
        }

        if (!ChannelNames.IsValidEvent(message.Event))
        {
            Error(channel, "invalid_event", $"event must be 1 to {ChannelNames.MaxEventLength} characters.");
            return;
        }

        _hub.Broadcast(Scope, channel, message.Event!, message.Data, this);
    }

    private void Track(string channel, JsonElement? data)
    {
        if (!_channels.Contains(channel))
        {
            Error(channel, "not_subscribed", $"Subscribe to '{channel}' before tracking presence.");
            return;
        }

        var value = ChannelHub.Present(data);
        if (System.Runtime.InteropServices.JsonMarshal.GetRawUtf8Value(value).Length > _config.MaxPresenceDataBytes)
        {
            Error(channel, "presence_too_large", $"Presence data is limited to {_config.MaxPresenceDataBytes} bytes.");
            return;
        }

        if (_hub.Track(this, channel, value) is { } refused)
        {
            Error(channel, refused.Code, refused.Message);
        }
    }

    private void Error(string channel, string code, string message) =>
        TryEnqueue(ChannelHub.ErrorFrame(channel, code, message));

    private async Task WriteLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var frame in _outbound.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                await _socket.SendAsync(frame, WebSocketMessageType.Text, endOfMessage: true, cancellationToken).ConfigureAwait(false);
            }

            await CloseAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
        {
            Terminate(new ChannelCloseReason(WebSocketCloseStatus.NormalClosure, "closed", "The connection closed."));
        }
    }

    private async Task ReauthorizeLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                wait.CancelAfter(_config.ReauthorizeInterval);
                try
                {
                    await _reauthSignal.Reader.ReadAsync(wait.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                }

                if (await _reauthorize(cancellationToken).ConfigureAwait(false) is { } denied)
                {
                    TryEnqueueFinal(ChannelHub.ErrorFrame(string.Empty, denied.Code, denied.Message));
                    Terminate(denied);
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            LogConnectionFailed(_logger, ex);
        }
    }

    private void TryEnqueueFinal(byte[] frame) => _outbound.Writer.TryWrite(frame);

    private async Task CloseAsync()
    {
        var reason = Volatile.Read(ref _close) ?? new ChannelCloseReason(WebSocketCloseStatus.NormalClosure, "closed", "Closed.");
        if (_socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
        {
            return;
        }

        using var timeout = new CancellationTokenSource(_config.CloseTimeout);
        try
        {
            await _socket.CloseOutputAsync(reason.Status, reason.Code, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
        {
            _socket.Abort();
        }
    }

    [LoggerMessage(EventId = 7703, Level = LogLevel.Warning, Message = "Channel connection failed")]
    private static partial void LogConnectionFailed(ILogger logger, Exception exception);
}
