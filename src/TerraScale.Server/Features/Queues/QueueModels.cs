using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TerraScale.Server.Features.Queues;

public sealed record EnqueueJobRequest(
    string Key,
    [property: JsonConverter(typeof(QueuePayloadConverter))] JsonElement Payload,
    int DelaySeconds = 0);

internal sealed class QueuePayloadConverter : JsonConverter<JsonElement>
{
    public override JsonElement Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        JsonElement.ParseValue(ref reader);

    public override void Write(Utf8JsonWriter writer, JsonElement value, JsonSerializerOptions options) =>
        writer.WriteRawValue(JsonMarshal.GetRawUtf8Value(value), skipInputValidation: true);
}

public sealed record LeaseJobRequest(int Seconds = 30);

public sealed record CompleteJobRequest(string Receipt);

public sealed record ReleaseJobRequest(string Receipt, int DelaySeconds = 0);

public sealed record QueueJob(
    string Id,
    string Queue,
    string Status,
    DateTimeOffset AvailableAt,
    int Attempts,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt);

public sealed record JobLease(QueueJob? Job, string? Receipt, JsonElement? Payload, DateTimeOffset? ExpiresAt);

public sealed record QueueFailure(int Status, string Code, string Message);

public readonly union QueueOutcome(QueueJob, JobLease, QueueFailure);
