using System.Text.Json;

namespace TerraScale.Guest;

public sealed record PublishAck(string Delivered);
public sealed record LogWriteStatus(bool Accepted, bool Truncated);

public readonly union PublishResult(PublishAck, HostError);
public readonly union LogResult(LogWriteStatus, HostError);

public sealed class RealtimeClient
{
    public PublishResult Publish(
        string room,
        string eventName,
        Action<Utf8JsonWriter>? writeData = null,
        ReadOnlySpan<byte> body = default)
    {
        return GuestAbi.Call(HostModule.Realtime, w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "publish");
            w.WriteString("room", room);
            w.WriteString("event", eventName);
            if (writeData is not null)
            {
                w.WritePropertyName("data");
                writeData(w);
            }

            w.WriteEndObject();
        }, body) switch
        {
            HostRawOk ok => new PublishAck(GuestJson.GetString(ok.Result, "delivered", "accepted")),
            HostError err => err,
        };
    }
}

public sealed class LogClient
{
    public LogResult Write(string level, string message, Action<Utf8JsonWriter>? writeFields = null)
    {
        return GuestAbi.Call(HostModule.Log, w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "write");
            w.WriteString("level", level);
            w.WriteString("message", message);
            if (writeFields is not null)
            {
                w.WritePropertyName("fields");
                writeFields(w);
            }

            w.WriteEndObject();
        }) switch
        {
            HostRawOk ok => new LogWriteStatus(
                GuestJson.GetBool(ok.Result, "accepted", true),
                GuestJson.GetBool(ok.Result, "truncated")),
            HostError err => err,
        };
    }

    public LogResult Debug(string message, Action<Utf8JsonWriter>? writeFields = null) => Write("debug", message, writeFields);
    public LogResult Info(string message, Action<Utf8JsonWriter>? writeFields = null) => Write("info", message, writeFields);
    public LogResult Warn(string message, Action<Utf8JsonWriter>? writeFields = null) => Write("warn", message, writeFields);
    public LogResult Error(string message, Action<Utf8JsonWriter>? writeFields = null) => Write("error", message, writeFields);
}
