using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale.Guest;

public sealed record CronEvent(string Name, string ScheduledAt, int Attempt)
{
    internal static CronEvent FromMeta(JsonElement meta) =>
        new(
            GuestJson.GetString(meta, "name"),
            GuestJson.GetString(meta, "scheduledAt"),
            GuestJson.GetInt32(meta, "attempt", 1));
}

public sealed record QueueMessageEvent(
    string Queue,
    string Id,
    int Attempt,
    JsonElement Payload,
    RequestTenant? Tenant)
{
    public DecodedResult<T> DecodePayload<T>(JsonTypeInfo<T> typeInfo) =>
        GuestJson.Deserialize(Payload, typeInfo);

    internal static QueueMessageEvent FromMeta(JsonElement meta) =>
        new(
            GuestJson.GetString(meta, "queue"),
            GuestJson.GetString(meta, "id"),
            GuestJson.GetInt32(meta, "attempt", 1),
            GuestJson.GetElement(meta, "payload"),
            AppRequest.ParseTenant(meta));
}

public sealed record BackgroundOk
{
    public static readonly BackgroundOk Value = new();
}

public sealed record BackgroundFailure(string Message);
public readonly union BackgroundOutcome(BackgroundOk, BackgroundFailure);
