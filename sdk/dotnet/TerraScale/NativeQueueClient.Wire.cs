using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale;

public sealed partial class NativeQueueClient
{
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
                options.Group,
                options.OnDuplicate == QueueDuplicateAction.Replace ? "replace" : null,
                options.Priority,
                options.ExpiresIn is { } lives ? CeilMs(lives) : null,
                options.Tenant);
    }

    private static ApiFailure? ValidateSendOptions(QueueSendOptions? options)
    {
        if (options is null)
        {
            return null;
        }
        if (options.Delay is { } delay && (delay < TimeSpan.Zero || delay > MaxDelay))
        {
            return MessagingNames.Invalid("Delay must be between 0 and 7 days.");
        }
        if (options.Delay is not null && options.DeliverAt is not null)
        {
            return MessagingNames.Invalid("Pass Delay or DeliverAt, not both.");
        }
        if (options.DeduplicationId is { Length: 0 or > 128 } || options.Group is { Length: 0 or > 128 } || options.Tenant is { Length: 0 or > 128 })
        {
            return MessagingNames.Invalid("DeduplicationId, Group and Tenant must be 1 to 128 characters.");
        }
        if (options.Priority is < 0 or > 9)
        {
            return MessagingNames.Invalid("Priority must be from 0 to 9.");
        }
        if (options.Priority is > 0 && (options.Group is not null || options.Tenant is not null))
        {
            return MessagingNames.Invalid("A message with a group or tenant cannot have a priority.");
        }
        if (options.ExpiresIn is { } expiresIn && (expiresIn < TimeSpan.FromSeconds(1) || expiresIn > TimeSpan.FromDays(14)))
        {
            return MessagingNames.Invalid("ExpiresIn must be from 1 second to 14 days.");
        }
        if (options is { OnDuplicate: QueueDuplicateAction.Replace, DeduplicationId: null })
        {
            return MessagingNames.Invalid("Replacing a duplicate needs a DeduplicationId.");
        }
        return null;
    }

    internal static long CeilMs(TimeSpan value) =>
        value.Ticks <= 0 ? 0 : value.Ticks / TimeSpan.TicksPerMillisecond + (value.Ticks % TimeSpan.TicksPerMillisecond > 0 ? 1 : 0);

    private static void WriteSendOptions(Utf8JsonWriter writer, QueueSendOptions? options)
    {
        if (options is null)
        {
            return;
        }
        if (options.Delay is { } delay)
        {
            writer.WriteNumber("delayMs"u8, CeilMs(delay));
        }
        if (options.DeliverAt is { } deliverAt)
        {
            writer.WriteString("deliverAt"u8, deliverAt.ToUniversalTime());
        }
        if (options.DeduplicationId is { } dedup)
        {
            writer.WriteString("deduplicationId"u8, dedup);
        }
        if (options.Group is { } group)
        {
            writer.WriteString("group"u8, group);
        }
        if (options.Tenant is { } tenant)
        {
            writer.WriteString("tenant"u8, tenant);
        }
        if (options.OnDuplicate == QueueDuplicateAction.Replace)
        {
            writer.WriteString("onDuplicate"u8, "replace"u8);
        }
        if (options.Priority is { } priority)
        {
            writer.WriteNumber("priority"u8, priority);
        }
        if (options.ExpiresIn is { } expiresIn)
        {
            writer.WriteNumber("expiresInMs"u8, CeilMs(expiresIn));
        }
    }

    private static PooledJsonContent WriteReceiveContent(int limit, int? waitMs, int? visibilitySeconds, IReadOnlyList<QueueLeaseRef>? ack = null)
    {
        var buffer = new PooledBufferWriter(64 + Math.Min((ack?.Count ?? 0) * 96, 32_768));
        try
        {
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteNumber("limit"u8, limit);
                if (waitMs is { } w)
                {
                    writer.WriteNumber("waitMs"u8, w);
                }
                if (visibilitySeconds is { } v)
                {
                    writer.WriteNumber("visibilitySeconds"u8, v);
                }
                if (ack is { Count: > 0 })
                {
                    writer.WriteStartArray("ack"u8);
                    for (var i = 0; i < ack.Count; i++)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("id"u8, ack[i].Id);
                        writer.WriteString("lease"u8, ack[i].Lease);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                }
                writer.WriteEndObject();
            }
            return new PooledJsonContent(buffer);
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    private TimeSpan? LongPollTimeout(int? waitMs)
    {
        if (waitMs is not > 0)
        {
            return null;
        }
        var policy = Transport.Policy;
        var needed = TimeSpan.FromMilliseconds(waitMs.Value) + TimeSpan.FromSeconds(10);
        return policy.Timeout == Timeout.InfiniteTimeSpan || policy.Timeout > needed ? null : needed;
    }

    private static ApiFailure EmptyBodyFailure(HttpResponseMessage response, string message) =>
        new UnexpectedResponse((int)response.StatusCode, ApiErrorCodes.EmptyResponse, message, SdkTransport.RequestIdOf(response));

    internal static SendQueueMessageOutcome ParseSent(ReadOnlyMemory<byte> utf8, HttpResponseMessage response)
    {
        var reader = new Utf8JsonReader(utf8.Span);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("Expected object.");
        }
        string? id = null;
        string? replaced = null;
        var duplicate = false;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw new JsonException("Expected property name.");
            }
            if (reader.ValueTextEquals("id"u8))
            {
                reader.Read();
                id = reader.GetString();
            }
            else if (reader.ValueTextEquals("duplicate"u8))
            {
                reader.Read();
                duplicate = reader.GetBoolean();
            }
            else if (reader.ValueTextEquals("replaced"u8))
            {
                reader.Read();
                replaced = reader.GetString();
            }
            else
            {
                reader.Read();
                reader.Skip();
            }
        }
        return id is null ? EmptyBodyFailure(response, "Missing id.") : new QueueSent(id, duplicate) { Replaced = replaced };
    }

    internal static SendQueueBatchOutcome ParseBatch(ReadOnlyMemory<byte> utf8, HttpResponseMessage response) =>
        JsonSerializer.Deserialize(utf8.Span, SdkWireJsonContext.Default.QueueBatchResponse) is { } value
            ? value
            : EmptyBodyFailure(response, "The response body was null.");

    private static ReceiveQueueOutcome ParseReceive(ReadOnlyMemory<byte> utf8, HttpResponseMessage response) =>
        JsonSerializer.Deserialize(utf8.Span, SdkWireJsonContext.Default.QueueReceiveResponse) is { } value
            ? value
            : EmptyBodyFailure(response, "The response body was null.");

    private static ReceiveTypedOutcome<T> ParseReceiveTyped<T>(ReadOnlyMemory<byte> utf8, HttpResponseMessage response, JsonTypeInfo<T> typeInfo)
    {
        var reader = new Utf8JsonReader(utf8.Span);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("Expected object.");
        }
        var items = new List<TypedQueueItem<T>>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (!reader.ValueTextEquals("messages"u8))
            {
                reader.Read();
                reader.Skip();
                continue;
            }
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
            {
                throw new JsonException("Expected messages array.");
            }
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    throw new JsonException("Expected message object.");
                }
                string id = string.Empty;
                T? body = default;
                string? group = null;
                string? tenant = null;
                int attempt = 0;
                DateTimeOffset enqueuedAt = default;
                string lease = string.Empty;
                DateTimeOffset expiresAt = default;
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    if (reader.ValueTextEquals("id"u8))
                    {
                        reader.Read();
                        id = reader.GetString() ?? string.Empty;
                    }
                    else if (reader.ValueTextEquals("body"u8))
                    {
                        reader.Read();
                        body = JsonSerializer.Deserialize(ref reader, typeInfo);
                    }
                    else if (reader.ValueTextEquals("group"u8))
                    {
                        reader.Read();
                        group = reader.TokenType == JsonTokenType.Null ? null : reader.GetString();
                    }
                    else if (reader.ValueTextEquals("tenant"u8))
                    {
                        reader.Read();
                        tenant = reader.TokenType == JsonTokenType.Null ? null : reader.GetString();
                    }
                    else if (reader.ValueTextEquals("attempt"u8))
                    {
                        reader.Read();
                        attempt = reader.GetInt32();
                    }
                    else if (reader.ValueTextEquals("enqueuedAt"u8))
                    {
                        reader.Read();
                        enqueuedAt = reader.GetDateTimeOffset();
                    }
                    else if (reader.ValueTextEquals("lease"u8))
                    {
                        reader.Read();
                        lease = reader.GetString() ?? string.Empty;
                    }
                    else if (reader.ValueTextEquals("expiresAt"u8))
                    {
                        reader.Read();
                        expiresAt = reader.GetDateTimeOffset();
                    }
                    else
                    {
                        reader.Read();
                        reader.Skip();
                    }
                }
                items.Add(new TypedQueueItem<T>(id, body, group, tenant, attempt, enqueuedAt, lease, expiresAt));
            }
        }
        return items;
    }

    internal static QueueMutationOutcome ParseMutation(ReadOnlyMemory<byte> utf8, HttpResponseMessage response)
    {
        var reader = new Utf8JsonReader(utf8.Span);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("Expected object.");
        }
        string? id = null;
        DateTimeOffset? expiresAt = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.ValueTextEquals("id"u8))
            {
                reader.Read();
                id = reader.GetString();
            }
            else if (reader.ValueTextEquals("expiresAt"u8))
            {
                reader.Read();
                expiresAt = reader.TokenType == JsonTokenType.Null ? null : reader.GetDateTimeOffset();
            }
            else
            {
                reader.Read();
                reader.Skip();
            }
        }
        return id is null ? EmptyBodyFailure(response, "Missing id.") : new QueueMutation(id, expiresAt);
    }

    internal static QueueAckBatchOutcome ParseAckBatch(ReadOnlyMemory<byte> utf8, HttpResponseMessage response) =>
        JsonSerializer.Deserialize(utf8.Span, SdkWireJsonContext.Default.QueueAckBatchResponse) is { } value
            ? value
            : EmptyBodyFailure(response, "The response body was null.");

    private static ApiFailure? VisibilityError(TimeSpan? visibility) =>
        visibility is { } v && (v < TimeSpan.FromSeconds(1) || v > MaxVisibility)
            ? MessagingNames.Invalid("Visibility must be from 1 second to 1 hour.")
            : null;

    private static int? Seconds(TimeSpan? value) => value is { } v ? (int)Math.Ceiling(v.TotalSeconds) : null;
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
