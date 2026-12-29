using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale.Guest;

public sealed record JobScheduled(string Id, string DueAt, bool Deduplicated);
public sealed record JobCancelled(string Id, bool Cancelled, bool AlreadyCancelled);

public sealed record JobInfo(
    string Id,
    string Export,
    JsonElement Payload,
    string DueAt,
    string State,
    int Attempts,
    int MaxAttempts,
    string CreatedAt,
    string UpdatedAt,
    string? DedupeKey,
    string? LastError,
    string? FinishedAt);

public readonly union JobScheduleResult(JobScheduled, HostError);
public readonly union JobCancelResult(JobCancelled, HostError);
public readonly union JobInfoResult(JobInfo, HostError);

public sealed class JobsClient
{
    public JobScheduleResult Schedule(
        string exportName,
        Action<Utf8JsonWriter> writePayload,
        string? runAt = null,
        double? delaySeconds = null,
        string? dedupeKey = null,
        int? maxAttempts = null)
    {
        return GuestAbi.Call(HostModule.Jobs, w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "schedule");
            w.WriteString("export", exportName);
            w.WritePropertyName("payload");
            writePayload(w);
            if (runAt is not null)
            {
                w.WriteString("runAt", runAt);
            }
            else if (delaySeconds is { } d)
            {
                w.WriteNumber("delaySeconds", d);
            }

            if (dedupeKey is not null)
            {
                w.WriteString("dedupeKey", dedupeKey);
            }

            if (maxAttempts is { } m)
            {
                w.WriteNumber("maxAttempts", m);
            }

            w.WriteEndObject();
        }) switch
        {
            HostRawOk ok => new JobScheduled(
                GuestJson.GetString(ok.Result, "id"),
                GuestJson.GetString(ok.Result, "dueAt"),
                GuestJson.GetBool(ok.Result, "deduplicated")),
            HostError err => err,
        };
    }

    public JobScheduleResult Schedule<T>(
        string exportName,
        T payload,
        JsonTypeInfo<T> typeInfo,
        string? runAt = null,
        double? delaySeconds = null,
        string? dedupeKey = null,
        int? maxAttempts = null) =>
        Schedule(exportName, w => JsonSerializer.Serialize(w, payload, typeInfo), runAt, delaySeconds, dedupeKey, maxAttempts);

    public JobCancelResult Cancel(string id)
    {
        return GuestAbi.Call(HostModule.Jobs, w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "cancel");
            w.WriteString("id", id);
            w.WriteEndObject();
        }) switch
        {
            HostRawOk ok => new JobCancelled(
                GuestJson.GetString(ok.Result, "id", id),
                GuestJson.GetBool(ok.Result, "cancelled", true),
                GuestJson.GetBool(ok.Result, "alreadyCancelled")),
            HostError err => err,
        };
    }

    public JobInfoResult Get(string id)
    {
        return GuestAbi.Call(HostModule.Jobs, w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "get");
            w.WriteString("id", id);
            w.WriteEndObject();
        }) switch
        {
            HostRawOk ok => new JobInfo(
                GuestJson.GetString(ok.Result, "id"),
                GuestJson.GetString(ok.Result, "export"),
                GuestJson.GetElement(ok.Result, "payload"),
                GuestJson.GetString(ok.Result, "dueAt"),
                GuestJson.GetString(ok.Result, "state"),
                GuestJson.GetInt32(ok.Result, "attempts"),
                GuestJson.GetInt32(ok.Result, "maxAttempts"),
                GuestJson.GetString(ok.Result, "createdAt"),
                GuestJson.GetString(ok.Result, "updatedAt"),
                GuestJson.GetOptionalString(ok.Result, "dedupeKey"),
                GuestJson.GetOptionalString(ok.Result, "lastError"),
                GuestJson.GetOptionalString(ok.Result, "finishedAt")),
            HostError err => err,
        };
    }
}
