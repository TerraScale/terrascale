using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale;

public sealed partial class NativeQueueClient
{
    public const int MaxBatchMessages = 250;

    public const int MaxReceiveMessages = 100;

    public const int MaxReplayIds = 100;

    public const int MaxErrorLength = 2000;

    public static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan MaxVisibility = TimeSpan.FromHours(1);

    public static readonly TimeSpan MaxDelay = TimeSpan.FromDays(7);

    private static readonly Func<ReadOnlyMemory<byte>, HttpResponseMessage, SendQueueMessageOutcome> ParseSentDelegate = ParseSent;
    private static readonly Func<ReadOnlyMemory<byte>, HttpResponseMessage, SendQueueBatchOutcome> ParseBatchDelegate = ParseBatch;
    private static readonly Func<ReadOnlyMemory<byte>, HttpResponseMessage, ReceiveQueueOutcome> ParseReceiveDelegate = ParseReceive;
    private static readonly Func<ReadOnlyMemory<byte>, HttpResponseMessage, QueueMutationOutcome> ParseMutationDelegate = ParseMutation;
    private static readonly Func<ReadOnlyMemory<byte>, HttpResponseMessage, QueueAckBatchOutcome> ParseAckBatchDelegate = ParseAckBatch;

    private readonly DatabaseClient _database;
    private readonly string _path;
    private readonly string _sendPath;
    private readonly string _batchPath;
    private readonly string _receivePath;
    private readonly string _ackPath;
    private readonly string _ackBatchPath;
    private readonly string _retryPath;
    private readonly string _extendPath;
    private readonly Uri? _sendUri;
    private readonly Uri? _batchUri;
    private readonly Uri? _receiveUri;
    private readonly Uri? _ackUri;
    private readonly Uri? _ackBatchUri;
    private readonly Uri? _retryUri;
    private readonly Uri? _extendUri;
    private readonly string? _dbKey;
    private readonly ApiFailure? _invalidName;
    private readonly bool _autoBatch;

    internal NativeQueueClient(DatabaseClient database, string name, bool autoBatch = true)
    {
        ArgumentNullException.ThrowIfNull(name);
        _database = database;
        Name = name;
        _autoBatch = autoBatch;
        _invalidName = MessagingNames.Validate("queue", name);
        _path = $"{database.Path}/queues/{SdkPath.Segment(name)}";
        _sendPath = $"{_path}/send";
        _batchPath = $"{_path}/batch";
        _receivePath = $"{_path}/receive";
        _ackPath = $"{_path}/ack";
        _ackBatchPath = $"{_path}/ack/batch";
        _retryPath = $"{_path}/retry";
        _extendPath = $"{_path}/extend";
        if (_invalidName is null)
        {
            var baseUri = database.Transport.BaseAddress;
            _sendUri = new Uri(baseUri, _sendPath);
            _batchUri = new Uri(baseUri, _batchPath);
            _receiveUri = new Uri(baseUri, _receivePath);
            _ackUri = new Uri(baseUri, _ackPath);
            _ackBatchUri = new Uri(baseUri, _ackBatchPath);
            _retryUri = new Uri(baseUri, _retryPath);
            _extendUri = new Uri(baseUri, _extendPath);
            _dbKey = database.Transport.QueueDbKey(_path);
        }
    }

    public string Name { get; }

    public bool AutoBatch => _autoBatch;

    public NativeQueueClient WithAutoBatch(bool autoBatch) =>
        _autoBatch == autoBatch ? this : new(_database, Name, autoBatch);

    private SdkTransport Transport => _database.Transport;

    public Task<GetQueueOutcome> GetAsync(CancellationToken cancellationToken = default)
    {
        if (_invalidName is { } invalidName)
        {
            return Task.FromResult<GetQueueOutcome>(invalidName);
        }
        return Transport.GetAsync<QueueStats, GetQueueOutcome>(
            _path,
            SdkWireJsonContext.Default.QueueStats,
            static stats => stats,
            cancellationToken);
    }

    public Task<SendQueueMessageOutcome> SendAsync(JsonElement body, QueueSendOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (_invalidName is { } invalidName)
        {
            return Task.FromResult<SendQueueMessageOutcome>(invalidName);
        }
        if (body.ValueKind == JsonValueKind.Undefined)
        {
            return Task.FromResult<SendQueueMessageOutcome>(MessagingNames.Invalid("Queue message body must be a JSON value."));
        }
        if (ValidateSendOptions(options) is { } invalidOptions)
        {
            return Task.FromResult<SendQueueMessageOutcome>(invalidOptions);
        }
        var buffer = new PooledBufferWriter(512);
        try
        {
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WritePropertyName("body"u8);
                body.WriteTo(writer);
                WriteSendOptions(writer, options);
                writer.WriteEndObject();
            }
            if (_autoBatch && Transport.QueueBatchers is { } pool)
            {
                return EnqueuePooledSendAsync(pool, options?.DeduplicationId is not null, buffer, cancellationToken);
            }
            return Transport.SendQueueJsonAsync(_sendUri, _sendPath, _dbKey, new PooledJsonContent(buffer), options?.DeduplicationId is not null, null, ParseSentDelegate, cancellationToken);
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    public Task<SendQueueMessageOutcome> SendAsync<T>(T body, QueueSendOptions? options = null, CancellationToken cancellationToken = default) =>
        body is IReadOnlyDictionary<string, object?> fields
            ? SendAsync(SdkDynamicWriter.ToElement(fields), options, cancellationToken)
            : SendAsync(body, TerraScaleCodecRegistry.ResolveWithCodec<T>(Transport.UserJsonOptions).TypeInfo, options, cancellationToken);

    public Task<SendQueueMessageOutcome> SendAsync<T>(T body, JsonTypeInfo<T> typeInfo, QueueSendOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        if (_invalidName is { } invalidName)
        {
            return Task.FromResult<SendQueueMessageOutcome>(invalidName);
        }
        if (ValidateSendOptions(options) is { } invalidOptions)
        {
            return Task.FromResult<SendQueueMessageOutcome>(invalidOptions);
        }
        var buffer = new PooledBufferWriter(512);
        try
        {
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WritePropertyName("body"u8);
                JsonSerializer.Serialize(writer, body, typeInfo);
                WriteSendOptions(writer, options);
                writer.WriteEndObject();
            }
            if (_autoBatch && Transport.QueueBatchers is { } pool)
            {
                return EnqueuePooledSendAsync(pool, options?.DeduplicationId is not null, buffer, cancellationToken);
            }
            return Transport.SendQueueJsonAsync(_sendUri, _sendPath, _dbKey, new PooledJsonContent(buffer), options?.DeduplicationId is not null, null, ParseSentDelegate, cancellationToken);
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    private Task<SendQueueMessageOutcome> EnqueuePooledSendAsync(QueueBatcherPool pool, bool retryable, PooledBufferWriter buffer, CancellationToken cancellationToken)
    {
        if (!Transport.HasDynamicQueueToken)
        {
            return pool.SendAsync(
                Transport,
                _path,
                _sendPath,
                _batchPath,
                _sendUri,
                _batchUri,
                _dbKey,
                Transport.Session.CredentialKey,
                retryable,
                buffer,
                cancellationToken);
        }
        return EnqueueDynamicSendAsync(pool, retryable, buffer, cancellationToken);
    }

    private async Task<SendQueueMessageOutcome> EnqueueDynamicSendAsync(QueueBatcherPool pool, bool retryable, PooledBufferWriter buffer, CancellationToken cancellationToken)
    {
        string credKey;
        try
        {
            credKey = await Transport.ResolveQueueCredentialKeyAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
        return await pool.SendAsync(
            Transport,
            _path,
            _sendPath,
            _batchPath,
            _sendUri,
            _batchUri,
            _dbKey,
            credKey,
            retryable,
            buffer,
            cancellationToken).ConfigureAwait(false);
    }

    [System.Runtime.CompilerServices.OverloadResolutionPriority(1)]
    public Task<SendQueueBatchOutcome> SendBatchAsync(IReadOnlyList<QueueBatchMessage> messages, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (_invalidName is { } invalidName)
        {
            return Task.FromResult<SendQueueBatchOutcome>(invalidName);
        }
        var count = messages.Count;
        if (count is 0 or > MaxBatchMessages)
        {
            return Task.FromResult<SendQueueBatchOutcome>(MessagingNames.Invalid($"A queue batch holds 1 to {MaxBatchMessages} messages."));
        }
        var idempotent = true;
        for (var i = 0; i < count; i++)
        {
            var message = messages[i];
            ArgumentNullException.ThrowIfNull(message);
            if (message.Body.ValueKind == JsonValueKind.Undefined)
            {
                return Task.FromResult<SendQueueBatchOutcome>(MessagingNames.Invalid("Queue message body must be a JSON value."));
            }
            if (ValidateSendOptions(message.Options) is { } invalidOptions)
            {
                return Task.FromResult<SendQueueBatchOutcome>(invalidOptions);
            }
            idempotent &= message.Options?.DeduplicationId is not null;
        }
        var buffer = new PooledBufferWriter(Math.Min(count * 384, 65_536));
        try
        {
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteStartArray("messages"u8);
                for (var i = 0; i < count; i++)
                {
                    var message = messages[i];
                    writer.WriteStartObject();
                    writer.WritePropertyName("body"u8);
                    message.Body.WriteTo(writer);
                    WriteSendOptions(writer, message.Options);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            return Transport.SendQueueJsonAsync(_batchUri, _batchPath, _dbKey, new PooledJsonContent(buffer), idempotent, null, ParseBatchDelegate, cancellationToken);
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    public Task<SendQueueBatchOutcome> SendBatchAsync<T>(IReadOnlyList<T> bodies, QueueSendOptions? options = null, CancellationToken cancellationToken = default) =>
        bodies is IReadOnlyList<IReadOnlyDictionary<string, object?>> fields
            ? SendBatchAsync([.. fields.Select(SdkDynamicWriter.ToElement)], SdkWireJsonContext.Default.JsonElement, options, cancellationToken)
            : SendBatchAsync(bodies, TerraScaleCodecRegistry.ResolveWithCodec<T>(Transport.UserJsonOptions).TypeInfo, options, cancellationToken);

    public Task<SendQueueBatchOutcome> SendBatchAsync<T>(IReadOnlyList<T> bodies, JsonTypeInfo<T> typeInfo, QueueSendOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bodies);
        ArgumentNullException.ThrowIfNull(typeInfo);
        if (_invalidName is { } invalidName)
        {
            return Task.FromResult<SendQueueBatchOutcome>(invalidName);
        }
        var count = bodies.Count;
        if (count is 0 or > MaxBatchMessages)
        {
            return Task.FromResult<SendQueueBatchOutcome>(MessagingNames.Invalid($"A queue batch holds 1 to {MaxBatchMessages} messages."));
        }
        if (ValidateSendOptions(options) is { } invalidOptions)
        {
            return Task.FromResult<SendQueueBatchOutcome>(invalidOptions);
        }
        var buffer = new PooledBufferWriter(Math.Min(count * 384, 65_536));
        try
        {
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteStartArray("messages"u8);
                for (var i = 0; i < count; i++)
                {
                    writer.WriteStartObject();
                    writer.WritePropertyName("body"u8);
                    JsonSerializer.Serialize(writer, bodies[i], typeInfo);
                    WriteSendOptions(writer, options);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            return Transport.SendQueueJsonAsync(_batchUri, _batchPath, _dbKey, new PooledJsonContent(buffer), options?.DeduplicationId is not null, null, ParseBatchDelegate, cancellationToken);
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    public Task<ReceiveQueueOutcome> ReceiveAsync(QueueReceiveOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (_invalidName is { } invalidName)
        {
            return Task.FromResult<ReceiveQueueOutcome>(invalidName);
        }
        var limit = options?.Limit ?? 1;
        var wait = options?.Wait;
        var visibility = options?.Visibility;
        if (limit is < 1 or > MaxReceiveMessages)
        {
            return Task.FromResult<ReceiveQueueOutcome>(MessagingNames.Invalid($"Limit must be from 1 to {MaxReceiveMessages}."));
        }
        if (wait is { } w && (w < TimeSpan.Zero || w > MaxWait))
        {
            return Task.FromResult<ReceiveQueueOutcome>(MessagingNames.Invalid("Wait must be from 0 to 30 seconds."));
        }
        if (VisibilityError(visibility) is { } visibilityError)
        {
            return Task.FromResult<ReceiveQueueOutcome>(visibilityError);
        }
        var waitMs = wait is { } wv ? (int)Math.Min(CeilMs(wv), int.MaxValue) : (int?)null;
        var visSeconds = Seconds(visibility);
        var timeoutOverride = LongPollTimeout(waitMs);
        var content = WriteReceiveContent(limit, waitMs, visSeconds);
        return Transport.SendQueueJsonAsync(_receiveUri, _receivePath, _dbKey, content, false, timeoutOverride, ParseReceiveDelegate, cancellationToken);
    }

    internal readonly record struct TypedQueueItem<T>(
        string Id,
        T? Body,
        string? Group,
        int Attempt,
        DateTimeOffset EnqueuedAt,
        string Lease,
        DateTimeOffset ExpiresAt);

    internal readonly union ReceiveTypedOutcome<T>(List<TypedQueueItem<T>>, ApiFailure) : ISdkOutcome<ReceiveTypedOutcome<T>>
    {
        static ReceiveTypedOutcome<T> ISdkOutcome<ReceiveTypedOutcome<T>>.FromFailure(ApiFailure failure) => failure;
    }

    internal Task<ReceiveTypedOutcome<T>> ReceiveTypedAsync<T>(
        int limit,
        TimeSpan? wait,
        TimeSpan? visibility,
        JsonTypeInfo<T> typeInfo,
        CancellationToken cancellationToken)
    {
        var waitMs = wait is { } wv ? (int)Math.Min(CeilMs(wv), int.MaxValue) : (int?)null;
        var visSeconds = Seconds(visibility);
        var timeoutOverride = LongPollTimeout(waitMs);
        var content = WriteReceiveContent(limit, waitMs, visSeconds);
        return Transport.SendQueueJsonAsync(
            _receiveUri,
            _receivePath,
            _dbKey,
            content,
            false,
            timeoutOverride,
            (utf8, response) => ParseReceiveTyped(utf8, response, typeInfo),
            cancellationToken);
    }

    public Task<QueueMutationOutcome> AckAsync(QueueDelivery message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        return AckAsync(message.Id, message.Lease, cancellationToken);
    }

    public Task<QueueMutationOutcome> AckAsync(string id, string lease, CancellationToken cancellationToken = default)
    {
        if (_invalidName is { } invalidName)
        {
            return Task.FromResult<QueueMutationOutcome>(invalidName);
        }
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(lease))
        {
            return Task.FromResult<QueueMutationOutcome>(MessagingNames.Invalid("A queue message id and lease are required."));
        }
        if (_autoBatch && Transport.QueueBatchers is { } pool)
        {
            if (!Transport.HasDynamicQueueToken)
            {
                return pool.AckAsync(
                    Transport,
                    _path,
                    _ackPath,
                    _ackBatchPath,
                    _ackUri,
                    _ackBatchUri,
                    _dbKey,
                    Transport.Session.CredentialKey,
                    id,
                    lease,
                    cancellationToken);
            }
            return EnqueueDynamicAckAsync(pool, id, lease, cancellationToken);
        }
        var buffer = new PooledBufferWriter(128);
        try
        {
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("id"u8, id);
                writer.WriteString("lease"u8, lease);
                writer.WriteEndObject();
            }
            return Transport.SendQueueJsonAsync(_ackUri, _ackPath, _dbKey, new PooledJsonContent(buffer), false, null, ParseMutationDelegate, cancellationToken);
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    private async Task<QueueMutationOutcome> EnqueueDynamicAckAsync(QueueBatcherPool pool, string id, string lease, CancellationToken cancellationToken)
    {
        var credKey = await Transport.ResolveQueueCredentialKeyAsync(cancellationToken).ConfigureAwait(false);
        return await pool.AckAsync(
            Transport,
            _path,
            _ackPath,
            _ackBatchPath,
            _ackUri,
            _ackBatchUri,
            _dbKey,
            credKey,
            id,
            lease,
            cancellationToken).ConfigureAwait(false);
    }

    public Task<QueueAckBatchOutcome> AckBatchAsync(IReadOnlyList<QueueLeaseRef> messages, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (_invalidName is { } invalidName)
        {
            return Task.FromResult<QueueAckBatchOutcome>(invalidName);
        }
        var count = messages.Count;
        if (count is 0 or > MaxBatchMessages)
        {
            return Task.FromResult<QueueAckBatchOutcome>(MessagingNames.Invalid($"A queue ack batch holds 1 to {MaxBatchMessages} messages."));
        }
        for (var i = 0; i < count; i++)
        {
            var item = messages[i];
            if (string.IsNullOrEmpty(item.Id) || string.IsNullOrEmpty(item.Lease))
            {
                return Task.FromResult<QueueAckBatchOutcome>(MessagingNames.Invalid("A queue message id and lease are required."));
            }
        }
        var buffer = new PooledBufferWriter(Math.Min(count * 96, 32_768));
        try
        {
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteStartArray("messages"u8);
                for (var i = 0; i < count; i++)
                {
                    var item = messages[i];
                    writer.WriteStartObject();
                    writer.WriteString("id"u8, item.Id);
                    writer.WriteString("lease"u8, item.Lease);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            return Transport.SendQueueJsonAsync(_ackBatchUri, _ackBatchPath, _dbKey, new PooledJsonContent(buffer), false, null, ParseAckBatchDelegate, cancellationToken);
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    public Task<QueueAckBatchOutcome> AckBatchAsync(IReadOnlyList<QueueDelivery> messages, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var refs = new QueueLeaseRef[messages.Count];
        for (var i = 0; i < messages.Count; i++)
        {
            var m = messages[i];
            ArgumentNullException.ThrowIfNull(m);
            refs[i] = new QueueLeaseRef(m.Id, m.Lease);
        }
        return AckBatchAsync(refs, cancellationToken);
    }

    public Task<QueueMutationOutcome> RetryAsync(QueueDelivery message, TimeSpan? delay = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        return RetryAsync(message.Id, message.Lease, delay, null, cancellationToken);
    }

    public Task<QueueMutationOutcome> RetryAsync(QueueDelivery message, TimeSpan? delay, string? error, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        return RetryAsync(message.Id, message.Lease, delay, error, cancellationToken);
    }

    public Task<QueueMutationOutcome> RetryAsync(string id, string lease, TimeSpan? delay = null, string? error = null, CancellationToken cancellationToken = default)
    {
        if (_invalidName is { } invalidName)
        {
            return Task.FromResult<QueueMutationOutcome>(invalidName);
        }
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(lease))
        {
            return Task.FromResult<QueueMutationOutcome>(MessagingNames.Invalid("A queue message id and lease are required."));
        }
        if (delay is { } d && (d < TimeSpan.Zero || d > MaxDelay))
        {
            return Task.FromResult<QueueMutationOutcome>(MessagingNames.Invalid("Retry delay must be between 0 and 7 days."));
        }
        var buffer = new PooledBufferWriter(192);
        try
        {
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("id"u8, id);
                writer.WriteString("lease"u8, lease);
                if (delay is { } value)
                {
                    writer.WriteNumber("delayMs"u8, CeilMs(value));
                }
                if (error is not null)
                {
                    writer.WriteString("error"u8, error);
                }
                writer.WriteEndObject();
            }
            return Transport.SendQueueJsonAsync(_retryUri, _retryPath, _dbKey, new PooledJsonContent(buffer), false, null, ParseMutationDelegate, cancellationToken);
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    public Task<QueueMutationOutcome> ExtendAsync(QueueDelivery message, TimeSpan? visibility = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        return ExtendAsync(message.Id, message.Lease, visibility, cancellationToken);
    }

    public Task<QueueMutationOutcome> ExtendAsync(string id, string lease, TimeSpan? visibility = null, CancellationToken cancellationToken = default)
    {
        if (_invalidName is { } invalidName)
        {
            return Task.FromResult<QueueMutationOutcome>(invalidName);
        }
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(lease))
        {
            return Task.FromResult<QueueMutationOutcome>(MessagingNames.Invalid("A queue message id and lease are required."));
        }
        if (VisibilityError(visibility) is { } invalid)
        {
            return Task.FromResult<QueueMutationOutcome>(invalid);
        }
        var buffer = new PooledBufferWriter(160);
        try
        {
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("id"u8, id);
                writer.WriteString("lease"u8, lease);
                if (Seconds(visibility) is { } seconds)
                {
                    writer.WriteNumber("visibilitySeconds"u8, seconds);
                }
                writer.WriteEndObject();
            }
            return Transport.SendQueueJsonAsync(_extendUri, _extendPath, _dbKey, new PooledJsonContent(buffer), false, null, ParseMutationDelegate, cancellationToken);
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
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
            HttpMethod.Patch,
            _path,
            configuration,
            SdkWireJsonContext.Default.QueueConfiguration,
            SdkWireJsonContext.Default.QueueStats,
            static stats => stats,
            cancellationToken);
    }

    public Task<DeleteQueueOutcome> DeleteAsync(bool force = false, CancellationToken cancellationToken = default)
    {
        if (_invalidName is { } invalidName)
        {
            return Task.FromResult<DeleteQueueOutcome>(invalidName);
        }
        var path = force ? $"{_path}?force=true" : _path;
        return Transport.DeleteAsync<QueueDeletedResponse, DeleteQueueOutcome>(
            path,
            SdkWireJsonContext.Default.QueueDeletedResponse,
            static deleted => deleted,
            cancellationToken);
    }

    public Task<ListQueueMessagesOutcome> ListMessagesAsync(QueueBrowseOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (_invalidName is { } invalidName)
        {
            return Task.FromResult<ListQueueMessagesOutcome>(invalidName);
        }
        options ??= new QueueBrowseOptions();
        if (options.State is not (QueueMessageStates.Ready or QueueMessageStates.Delayed or QueueMessageStates.InFlight or QueueMessageStates.Dead))
        {
            return Task.FromResult<ListQueueMessagesOutcome>(MessagingNames.Invalid("State must be ready, delayed, in_flight or dead."));
        }
        if (options.Limit is < 1 or > 100)
        {
            return Task.FromResult<ListQueueMessagesOutcome>(MessagingNames.Invalid("Limit must be from 1 to 100."));
        }
        var path = $"{_path}/messages?state={Uri.EscapeDataString(options.State)}";
        if (options.Limit is { } limit)
        {
            path = $"{path}&limit={limit}";
        }
        if (!string.IsNullOrEmpty(options.Cursor))
        {
            path = $"{path}&cursor={Uri.EscapeDataString(options.Cursor)}";
        }
        return Transport.GetAsync<QueueMessagesResponse, ListQueueMessagesOutcome>(
            path,
            SdkWireJsonContext.Default.QueueMessagesResponse,
            static page => page,
            cancellationToken);
    }

    public Task<GetQueueMessageOutcome> GetMessageAsync(string id, CancellationToken cancellationToken = default)
    {
        if (_invalidName is { } invalidName)
        {
            return Task.FromResult<GetQueueMessageOutcome>(invalidName);
        }
        if (string.IsNullOrEmpty(id))
        {
            return Task.FromResult<GetQueueMessageOutcome>(MessagingNames.Invalid("Message id must not be empty."));
        }
        return Transport.GetAsync<QueueMessageInfo, GetQueueMessageOutcome>(
            $"{_path}/messages/{SdkPath.Segment(id)}",
            SdkWireJsonContext.Default.QueueMessageInfo,
            static message => message,
            cancellationToken);
    }

    public Task<ReplayQueueOutcome> ReplayAsync(string id, CancellationToken cancellationToken = default)
    {
        if (_invalidName is { } invalidName)
        {
            return Task.FromResult<ReplayQueueOutcome>(invalidName);
        }
        if (string.IsNullOrEmpty(id))
        {
            return Task.FromResult<ReplayQueueOutcome>(MessagingNames.Invalid("Message id must not be empty."));
        }
        return Transport.SendBodyAsync<QueueReplayWire, QueueReplayResponse, ReplayQueueOutcome>(
            HttpMethod.Post,
            $"{_path}/replay",
            new QueueReplayWire(Id: id),
            SdkWireJsonContext.Default.QueueReplayWire,
            SdkWireJsonContext.Default.QueueReplayResponse,
            static replayed => replayed,
            cancellationToken);
    }

    public Task<ReplayQueueOutcome> ReplayAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (_invalidName is { } invalidName)
        {
            return Task.FromResult<ReplayQueueOutcome>(invalidName);
        }
        if (ids.Count is 0 or > MaxReplayIds)
        {
            return Task.FromResult<ReplayQueueOutcome>(MessagingNames.Invalid($"ids must contain 1 to {MaxReplayIds} message IDs."));
        }
        return Transport.SendBodyAsync<QueueReplayWire, QueueReplayResponse, ReplayQueueOutcome>(
            HttpMethod.Post,
            $"{_path}/replay",
            new QueueReplayWire(Ids: ids),
            SdkWireJsonContext.Default.QueueReplayWire,
            SdkWireJsonContext.Default.QueueReplayResponse,
            static replayed => replayed,
            cancellationToken);
    }

    public Task<ReplayQueueOutcome> ReplayAllAsync(CancellationToken cancellationToken = default)
    {
        if (_invalidName is { } invalidName)
        {
            return Task.FromResult<ReplayQueueOutcome>(invalidName);
        }
        return Transport.SendBodyAsync<QueueReplayWire, QueueReplayResponse, ReplayQueueOutcome>(
            HttpMethod.Post,
            $"{_path}/replay",
            new QueueReplayWire(All: true),
            SdkWireJsonContext.Default.QueueReplayWire,
            SdkWireJsonContext.Default.QueueReplayResponse,
            static replayed => replayed,
            cancellationToken);
    }

    public Task<PurgeQueueOutcome> PurgeAsync(string state, CancellationToken cancellationToken = default)
    {
        if (_invalidName is { } invalidName)
        {
            return Task.FromResult<PurgeQueueOutcome>(invalidName);
        }
        if (state is not (QueueMessageStates.Ready or QueueMessageStates.Delayed or QueueMessageStates.Dead))
        {
            return Task.FromResult<PurgeQueueOutcome>(MessagingNames.Invalid("State must be ready, delayed or dead."));
        }
        return Transport.SendBodyAsync<QueuePurgeWire, QueuePurgeResponse, PurgeQueueOutcome>(
            HttpMethod.Post,
            $"{_path}/purge",
            new QueuePurgeWire(state),
            SdkWireJsonContext.Default.QueuePurgeWire,
            SdkWireJsonContext.Default.QueuePurgeResponse,
            static purged => purged,
            cancellationToken);
    }

    internal static QueueSendWire? ToWire(JsonElement body, QueueSendOptions? options, out ApiFailure? failure)
    {
        failure = ValidateSendOptions(options);
        if (failure is not null)
        {
            return null;
        }
        if (body.ValueKind == JsonValueKind.Undefined)
        {
            failure = MessagingNames.Invalid("Queue message body must be a JSON value.");
            return null;
        }
        return options is null
            ? new QueueSendWire(body)
            : new QueueSendWire(
                body,
                options.Delay is { } d ? CeilMs(d) : null,
                options.DeliverAt?.ToUniversalTime(),
                options.DeduplicationId,
                options.Group);
    }
}
