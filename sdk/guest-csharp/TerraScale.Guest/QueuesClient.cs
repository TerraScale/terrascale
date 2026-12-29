using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale.Guest;

public sealed record QueueSendResponse(string Id, bool Deduplicated, string? VisibleAt, string? State);

public sealed record ReceivedQueueMessage(
    string Id,
    string Queue,
    JsonElement Payload,
    int Attempt,
    int MaxAttempts,
    string EnqueuedAt,
    string ExpiresAt,
    string Lease,
    string? Key,
    string? LastError)
{
    public DecodedResult<T> DecodePayload<T>(JsonTypeInfo<T> typeInfo) =>
        GuestJson.Deserialize(Payload, typeInfo);
}

public sealed record QueueMessageBatch(IReadOnlyList<ReceivedQueueMessage> Messages);
public sealed record QueueAckResponse(string Id, bool Acked);
public sealed record QueueRetryResponse(string Id, bool Retried, bool DeadLettered, int Attempt, string? VisibleAt, string? Reason);
public sealed record QueueDeadLetterResponse(string Id, bool DeadLettered, string? Reason, int Attempts);
public sealed record QueueExtendResponse(string Id, string Lease, string ExpiresAt);

public readonly union QueueSendResult(QueueSendResponse, HostError);
public readonly union QueueReceiveResult(QueueMessageBatch, HostError);
public readonly union QueueAckResult(QueueAckResponse, HostError);
public readonly union QueueRetryResult(QueueRetryResponse, HostError);
public readonly union QueueDeadLetterResult(QueueDeadLetterResponse, HostError);
public readonly union QueueExtendResult(QueueExtendResponse, HostError);

public sealed class QueuesClient
{
    public QueueSendResult Send(
        string queue,
        Action<Utf8JsonWriter> writePayload,
        double? delaySeconds = null,
        string? dedupeKey = null)
    {
        return GuestAbi.Call(HostModule.Queues, w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "send");
            w.WriteString("queue", queue);
            w.WritePropertyName("payload");
            writePayload(w);
            if (delaySeconds is { } d)
            {
                w.WriteNumber("delaySeconds", d);
            }

            if (dedupeKey is not null)
            {
                w.WriteString("dedupeKey", dedupeKey);
            }

            w.WriteEndObject();
        }) switch
        {
            HostRawOk ok => new QueueSendResponse(
                GuestJson.GetString(ok.Result, "id"),
                GuestJson.GetBool(ok.Result, "deduplicated"),
                GuestJson.GetOptionalString(ok.Result, "visibleAt"),
                GuestJson.GetOptionalString(ok.Result, "state")),
            HostError err => err,
        };
    }

    public QueueSendResult Send<T>(
        string queue,
        T payload,
        JsonTypeInfo<T> typeInfo,
        double? delaySeconds = null,
        string? dedupeKey = null) =>
        Send(queue, w => JsonSerializer.Serialize(w, payload, typeInfo), delaySeconds, dedupeKey);

    public QueueReceiveResult Receive(string queue, int? max = null, double? leaseSeconds = null)
    {
        return GuestAbi.Call(HostModule.Queues, w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "receive");
            w.WriteString("queue", queue);
            if (max is { } m)
            {
                w.WriteNumber("max", m);
            }

            if (leaseSeconds is { } ls)
            {
                w.WriteNumber("leaseSeconds", ls);
            }

            w.WriteEndObject();
        }) switch
        {
            HostRawOk ok => ParseBatch(ok.Result),
            HostError err => err,
        };
    }

    public QueueAckResult Ack(string queue, string id, string lease)
    {
        return GuestAbi.Call(HostModule.Queues, w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "ack");
            w.WriteString("queue", queue);
            w.WriteString("id", id);
            w.WriteString("lease", lease);
            w.WriteEndObject();
        }) switch
        {
            HostRawOk ok => new QueueAckResponse(
                GuestJson.GetString(ok.Result, "id", id),
                GuestJson.GetBool(ok.Result, "acked", true)),
            HostError err => err,
        };
    }

    public QueueRetryResult Retry(string queue, string id, string lease, double? delaySeconds = null, string? error = null)
    {
        return GuestAbi.Call(HostModule.Queues, w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "retry");
            w.WriteString("queue", queue);
            w.WriteString("id", id);
            w.WriteString("lease", lease);
            if (delaySeconds is { } d)
            {
                w.WriteNumber("delaySeconds", d);
            }

            if (error is not null)
            {
                w.WriteString("error", error);
            }

            w.WriteEndObject();
        }) switch
        {
            HostRawOk ok => new QueueRetryResponse(
                GuestJson.GetString(ok.Result, "id", id),
                GuestJson.GetBool(ok.Result, "retried"),
                GuestJson.GetBool(ok.Result, "deadLettered"),
                GuestJson.GetInt32(ok.Result, "attempt"),
                GuestJson.GetOptionalString(ok.Result, "visibleAt"),
                GuestJson.GetOptionalString(ok.Result, "reason")),
            HostError err => err,
        };
    }

    public QueueDeadLetterResult DeadLetter(string queue, string id, string lease, string? reason = null)
    {
        return GuestAbi.Call(HostModule.Queues, w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "deadLetter");
            w.WriteString("queue", queue);
            w.WriteString("id", id);
            w.WriteString("lease", lease);
            if (reason is not null)
            {
                w.WriteString("reason", reason);
            }

            w.WriteEndObject();
        }) switch
        {
            HostRawOk ok => new QueueDeadLetterResponse(
                GuestJson.GetString(ok.Result, "id", id),
                GuestJson.GetBool(ok.Result, "deadLettered", true),
                GuestJson.GetOptionalString(ok.Result, "reason"),
                GuestJson.GetInt32(ok.Result, "attempts")),
            HostError err => err,
        };
    }

    public QueueExtendResult Extend(string queue, string id, string lease, double leaseSeconds)
    {
        return GuestAbi.Call(HostModule.Queues, w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "extend");
            w.WriteString("queue", queue);
            w.WriteString("id", id);
            w.WriteString("lease", lease);
            w.WriteNumber("leaseSeconds", leaseSeconds);
            w.WriteEndObject();
        }) switch
        {
            HostRawOk ok => new QueueExtendResponse(
                GuestJson.GetString(ok.Result, "id", id),
                GuestJson.GetString(ok.Result, "lease", lease),
                GuestJson.GetString(ok.Result, "expiresAt")),
            HostError err => err,
        };
    }

    private static QueueMessageBatch ParseBatch(JsonElement el)
    {
        var messages = new List<ReceivedQueueMessage>();
        if (el.TryGetProperty("messages", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in arr.EnumerateArray())
            {
                if (m.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                messages.Add(new ReceivedQueueMessage(
                    GuestJson.GetString(m, "id"),
                    GuestJson.GetString(m, "queue"),
                    GuestJson.GetElement(m, "payload"),
                    GuestJson.GetInt32(m, "attempt"),
                    GuestJson.GetInt32(m, "maxAttempts"),
                    GuestJson.GetString(m, "enqueuedAt"),
                    GuestJson.GetString(m, "expiresAt"),
                    GuestJson.GetString(m, "lease"),
                    GuestJson.GetOptionalString(m, "key"),
                    GuestJson.GetOptionalString(m, "lastError")));
            }
        }

        return new QueueMessageBatch(messages);
    }
}
