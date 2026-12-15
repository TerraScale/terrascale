using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale.Sdk;

public sealed partial class NativeQueueClient
{
    public const int MaxBatchMessages = 250;

    public const int MaxReceiveMessages = 100;

    public static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan MaxVisibility = TimeSpan.FromHours(1);

    private readonly DatabaseClient _database;
    private readonly string _path;
    private readonly ApiFailure? _invalidName;

    internal NativeQueueClient(DatabaseClient database, string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        _database = database;
        Name = name;
        _invalidName = MessagingNames.Validate("queue", name);
        _path = $"{database.Path}/queues/{SdkPath.Segment(name)}";
    }

    public string Name { get; }

    private SdkTransport Transport => _database.Transport;

    public Task<SendQueueMessageOutcome> SendAsync(JsonElement body, QueueSendOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (Wire(body, options, out var wire) is { } invalid)
        {
            return Task.FromResult<SendQueueMessageOutcome>(invalid);
        }
        return Transport.SendBodyAsync<QueueSendWire, QueueSent, SendQueueMessageOutcome>(
            HttpMethod.Post,
            $"{_path}/send",
            wire,
            SdkWireJsonContext.Default.QueueSendWire,
            SdkWireJsonContext.Default.QueueSent,
            static sent => sent,
            cancellationToken);
    }

    public Task<SendQueueMessageOutcome> SendAsync<T>(T body, QueueSendOptions? options = null, CancellationToken cancellationToken = default) =>
        SendAsync(ToElement(body, TerraScaleCodecRegistry.ResolveWithCodec<T>(Transport.UserJsonOptions).TypeInfo), options, cancellationToken);

    public Task<SendQueueMessageOutcome> SendAsync<T>(T body, JsonTypeInfo<T> typeInfo, QueueSendOptions? options = null, CancellationToken cancellationToken = default) =>
        SendAsync(ToElement(body, typeInfo), options, cancellationToken);

    public Task<SendQueueBatchOutcome> SendBatchAsync(IReadOnlyList<QueueBatchMessage> messages, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (messages.Count is 0 or > MaxBatchMessages)
        {
            return Task.FromResult<SendQueueBatchOutcome>(MessagingNames.Invalid($"A queue batch holds 1 to {MaxBatchMessages} messages."));
        }
        var wires = new QueueSendWire[messages.Count];
        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            ArgumentNullException.ThrowIfNull(message);
            if (Wire(message.Body, message.Options, out var wire) is { } invalid)
            {
                return Task.FromResult<SendQueueBatchOutcome>(invalid);
            }
            wires[i] = wire;
        }
        return Transport.SendBodyAsync<QueueBatchWire, QueueBatchResponse, SendQueueBatchOutcome>(
            HttpMethod.Post,
            $"{_path}/batch",
            new QueueBatchWire(wires),
            SdkWireJsonContext.Default.QueueBatchWire,
            SdkWireJsonContext.Default.QueueBatchResponse,
            static sent => sent,
            cancellationToken);
    }

    public Task<SendQueueBatchOutcome> SendBatchAsync<T>(IReadOnlyList<T> bodies, QueueSendOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bodies);
        var typeInfo = TerraScaleCodecRegistry.ResolveWithCodec<T>(Transport.UserJsonOptions).TypeInfo;
        var messages = new QueueBatchMessage[bodies.Count];
        for (var i = 0; i < bodies.Count; i++)
        {
            messages[i] = new QueueBatchMessage(ToElement(bodies[i], typeInfo), options);
        }
        return SendBatchAsync(messages, cancellationToken);
    }

    public Task<ReceiveQueueOutcome> ReceiveAsync(QueueReceiveOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new QueueReceiveOptions();
        if (_invalidName is { } invalidName)
        {
            return Task.FromResult<ReceiveQueueOutcome>(invalidName);
        }
        if (options.Limit is < 1 or > MaxReceiveMessages)
        {
            return Task.FromResult<ReceiveQueueOutcome>(MessagingNames.Invalid($"Limit must be from 1 to {MaxReceiveMessages}."));
        }
        if (options.Wait is { } wait && (wait < TimeSpan.Zero || wait > MaxWait))
        {
            return Task.FromResult<ReceiveQueueOutcome>(MessagingNames.Invalid("Wait must be from 0 to 30 seconds."));
        }
        if (VisibilityError(options.Visibility) is { } visibilityError)
        {
            return Task.FromResult<ReceiveQueueOutcome>(visibilityError);
        }
        var waitMs = options.Wait is { } w ? (int)w.TotalMilliseconds : (int?)null;
        var transport = waitMs is > 0 ? LongPoll(TimeSpan.FromMilliseconds(waitMs.Value)) : Transport;
        return transport.SendBodyAsync<QueueReceiveWire, QueueReceiveResponse, ReceiveQueueOutcome>(
            HttpMethod.Post,
            $"{_path}/receive",
            new QueueReceiveWire(options.Limit, waitMs, Seconds(options.Visibility)),
            SdkWireJsonContext.Default.QueueReceiveWire,
            SdkWireJsonContext.Default.QueueReceiveResponse,
            static received => received,
            cancellationToken);
    }

    public Task<QueueMutationOutcome> AckAsync(QueueDelivery message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        return AckAsync(message.Id, message.Lease, cancellationToken);
    }

    public Task<QueueMutationOutcome> AckAsync(string id, string lease, CancellationToken cancellationToken = default) =>
        SettleAsync("ack", new QueueSettleWire(id, lease), cancellationToken);

    public Task<QueueMutationOutcome> RetryAsync(QueueDelivery message, TimeSpan? delay = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        return RetryAsync(message.Id, message.Lease, delay, cancellationToken);
    }

    public Task<QueueMutationOutcome> RetryAsync(string id, string lease, TimeSpan? delay = null, CancellationToken cancellationToken = default)
    {
        if (delay is { } d && d < TimeSpan.Zero)
        {
            return Task.FromResult<QueueMutationOutcome>(MessagingNames.Invalid("Retry delay must not be negative."));
        }
        return SettleAsync("retry", new QueueSettleWire(id, lease, DelayMs: delay is { } value ? (long)value.TotalMilliseconds : null), cancellationToken);
    }

    public Task<QueueMutationOutcome> ExtendAsync(QueueDelivery message, TimeSpan? visibility = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        return ExtendAsync(message.Id, message.Lease, visibility, cancellationToken);
    }

    public Task<QueueMutationOutcome> ExtendAsync(string id, string lease, TimeSpan? visibility = null, CancellationToken cancellationToken = default)
    {
        if (VisibilityError(visibility) is { } invalid)
        {
            return Task.FromResult<QueueMutationOutcome>(invalid);
        }
        return SettleAsync("extend", new QueueSettleWire(id, lease, VisibilitySeconds: Seconds(visibility)), cancellationToken);
    }

    public Task<ConfigureQueueOutcome> ConfigureAsync(QueueConfiguration configuration, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (_invalidName is { } invalidName)
        {
            return Task.FromResult<ConfigureQueueOutcome>(invalidName);
        }
        if (configuration.MaxAttempts is < 1 or > 100)
        {
            return Task.FromResult<ConfigureQueueOutcome>(MessagingNames.Invalid("Max attempts must be from 1 to 100."));
        }
        if (configuration.VisibilitySeconds is < 1 or > 3600)
        {
            return Task.FromResult<ConfigureQueueOutcome>(MessagingNames.Invalid("Visibility seconds must be from 1 to 3600."));
        }
        return Transport.SendBodyAsync<QueueConfiguration, QueueStats, ConfigureQueueOutcome>(
            HttpMethod.Post,
            $"{_path}/configure",
            configuration,
            SdkWireJsonContext.Default.QueueConfiguration,
            SdkWireJsonContext.Default.QueueStats,
            static stats => stats,
            cancellationToken);
    }

    public Task<ListDeadQueueOutcome> ListDeadAsync(CancellationToken cancellationToken = default)
    {
        if (_invalidName is { } invalidName)
        {
            return Task.FromResult<ListDeadQueueOutcome>(invalidName);
        }
        return Transport.GetAsync<QueueDeadResponse, ListDeadQueueOutcome>(
            $"{_path}/dead",
            SdkWireJsonContext.Default.QueueDeadResponse,
            static dead => dead,
            cancellationToken);
    }

    public Task<QueueMutationOutcome> ReplayAsync(string id, CancellationToken cancellationToken = default)
    {
        if (_invalidName is { } invalidName)
        {
            return Task.FromResult<QueueMutationOutcome>(invalidName);
        }
        if (string.IsNullOrEmpty(id))
        {
            return Task.FromResult<QueueMutationOutcome>(MessagingNames.Invalid("Message id must not be empty."));
        }
        return Transport.SendBodyAsync<QueueReplayWire, QueueMutation, QueueMutationOutcome>(
            HttpMethod.Post,
            $"{_path}/replay",
            new QueueReplayWire(id),
            SdkWireJsonContext.Default.QueueReplayWire,
            SdkWireJsonContext.Default.QueueMutation,
            static replayed => replayed,
            cancellationToken);
    }

    internal static QueueSendWire? ToWire(JsonElement body, QueueSendOptions? options, out ApiFailure? failure)
    {
        failure = null;
        if (body.ValueKind == JsonValueKind.Undefined)
        {
            failure = MessagingNames.Invalid("Queue message body must be a JSON value.");
            return null;
        }
        if (options is null)
        {
            return new QueueSendWire(body);
        }
        if (options.Delay is { } delay && delay < TimeSpan.Zero)
        {
            failure = MessagingNames.Invalid("Delay must not be negative.");
            return null;
        }
        if (options.Delay is not null && options.DeliverAt is not null)
        {
            failure = MessagingNames.Invalid("Pass Delay or DeliverAt, not both.");
            return null;
        }
        if (options.DeduplicationId is { Length: 0 } || options.Group is { Length: 0 })
        {
            failure = MessagingNames.Invalid("DeduplicationId and Group must not be empty.");
            return null;
        }
        return new QueueSendWire(
            body,
            options.Delay is { } d ? (long)d.TotalMilliseconds : null,
            options.DeliverAt?.ToUniversalTime(),
            options.DeduplicationId,
            options.Group);
    }

    private ApiFailure? Wire(JsonElement body, QueueSendOptions? options, out QueueSendWire wire)
    {
        wire = null!;
        if (_invalidName is { } invalidName)
        {
            return invalidName;
        }
        var built = ToWire(body, options, out var failure);
        if (built is null)
        {
            return failure;
        }
        wire = built;
        return null;
    }

    private Task<QueueMutationOutcome> SettleAsync(string action, QueueSettleWire wire, CancellationToken cancellationToken)
    {
        if (_invalidName is { } invalidName)
        {
            return Task.FromResult<QueueMutationOutcome>(invalidName);
        }
        if (string.IsNullOrEmpty(wire.Id) || string.IsNullOrEmpty(wire.Lease))
        {
            return Task.FromResult<QueueMutationOutcome>(MessagingNames.Invalid("A queue message id and lease are required."));
        }
        return Transport.SendBodyAsync<QueueSettleWire, QueueMutation, QueueMutationOutcome>(
            HttpMethod.Post,
            $"{_path}/{action}",
            wire,
            SdkWireJsonContext.Default.QueueSettleWire,
            SdkWireJsonContext.Default.QueueMutation,
            static mutation => mutation,
            cancellationToken);
    }

    private SdkTransport LongPoll(TimeSpan wait)
    {
        var policy = Transport.Policy;
        return policy.Timeout == Timeout.InfiniteTimeSpan || policy.Timeout > wait + TimeSpan.FromSeconds(10)
            ? Transport
            : Transport.WithPolicy(policy with { Timeout = wait + TimeSpan.FromSeconds(10) });
    }

    private static ApiFailure? VisibilityError(TimeSpan? visibility) =>
        visibility is { } v && (v < TimeSpan.FromSeconds(1) || v > MaxVisibility)
            ? MessagingNames.Invalid("Visibility must be from 1 second to 1 hour.")
            : null;

    private static int? Seconds(TimeSpan? value) => value is { } v ? (int)Math.Ceiling(v.TotalSeconds) : null;

    private static JsonElement ToElement<T>(T body, JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        return JsonSerializer.SerializeToElement(body, typeInfo);
    }
}

internal static class MessagingNames
{
    public static ApiFailure Invalid(string message) => new ValidationFailed(ApiErrorCodes.ValidationError, message);

    public static ApiFailure? Validate(string kind, string name)
    {
        if (name.Length is 0 or > 96)
        {
            return InvalidName(kind, name);
        }
        foreach (var c in name)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or ':' or '-'))
            {
                return InvalidName(kind, name);
            }
        }
        return null;
    }

    private static ApiFailure InvalidName(string kind, string name) =>
        new ValidationFailed(ApiErrorCodes.InvalidName, $"Invalid {kind} name '{name}': use 1 to 96 letters, digits, '_', ':' or '-'.");
}
