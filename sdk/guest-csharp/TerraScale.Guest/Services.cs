using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace TerraScale.Guest;

public sealed record InstanceInfo(string Id, string? Key, long Calls, string StartedAt)
{
    internal static InstanceInfo Read(JsonElement meta)
    {
        var value = GuestJson.GetElement(meta, "instance");
        return new(GuestJson.GetString(value, "id"), GuestJson.GetOptionalString(value, "key"),
            GuestJson.GetInt64(value, "calls"), GuestJson.GetString(value, "startedAt"));
    }
}


public static partial class AppRuntime
{
    public static InstanceInfo? Instance { get; private set; }
    public static RequestTenant? Tenant { get; private set; }
    public static string Version { get; private set; } = "";
    private static JsonElement sharedAssets;

    public static string Asset(string path, string? bundle = null) =>
        (bundle is null ? "" : GuestJson.GetString(sharedAssets, bundle)) + "/" + path.TrimStart('/');

    public static int RunStart(Func<InstanceInfo, BackgroundOutcome> start) => RunJob(_ => start(Instance!));
    public static int RunStop(Func<string, BackgroundOutcome> stop) => RunJob(meta => stop(GuestJson.GetString(meta, "reason")));

    public static int RunDescribeManifest(Action<Utf8JsonWriter> write) =>
        RunGuarded(_ => Reply(write));

    public static int RunAppCall(Func<DecodedFrame, JsonValue> handler) =>
        RunGuarded(frame => Reply(w =>
        {
            w.WriteStartObject();
            w.WritePropertyName("result");
            handler(frame).WriteTo(w);
            w.WriteEndObject();
        }));

    public static int RunPaymentQuote(Func<JsonElement, Wire.ExportPaymentQuoteOutput> handler) =>
        RunGuarded(frame => Reply(w =>
        {
            var quote = handler(frame.Meta);
            w.WriteStartObject();
            w.WriteString("reference", quote.Reference);
            w.WriteNumber("amount", quote.Amount);
            w.WriteString("currency", quote.Currency);
            w.WriteString("title", quote.Title);
            if (quote.Language is not null)
            {
                w.WriteString("language", quote.Language);
            }
            w.WriteEndObject();
        }));

    public static int RunPaymentConfirm(Func<JsonElement, AppResponse> handler) =>
        RunGuarded(frame =>
        {
            GuestAbi.WriteOutput(handler(frame.Meta).EncodeFrame());
            return 0;
        });

    private static int Reply(Action<Utf8JsonWriter> write)
    {
        GuestAbi.WriteOutput(AbiFrame.Encode(write));
        return 0;
    }

    private static int Dispatch(DecodedFrame frame, Func<DecodedFrame, int> run)
    {
        Instance = InstanceInfo.Read(frame.Meta);
        Tenant = AppRequest.ParseTenant(frame.Meta);
        Version = GuestJson.GetString(frame.Meta, "version");
        sharedAssets = GuestJson.GetElement(frame.Meta, "sharedAssets");
        try
        {
            return run(frame);
        }
        finally
        {
            Instance = null;
            Tenant = null;
            Version = "";
            sharedAssets = default;
        }
    }
}

public static partial class Apps
{
    public static HostRawResult Registry() => GuestAbi.Call(HostModule.AppCall, w =>
    {
        w.WriteStartObject();
        w.WriteString("op", "registry");
        w.WriteEndObject();
    });

    public static HostRawResult Call(string app, string export, JsonValue payload, ReadOnlySpan<byte> body = default) =>
        GuestAbi.Call(HostModule.AppCall, w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "call");
            w.WriteString("app", app);
            w.WriteString("export", export);
            w.WritePropertyName("payload");
            payload.WriteTo(w);
            w.WriteEndObject();
        }, body);

    public static HostRawResult PurgeCache(string[] tags, string[] paths) => GuestAbi.Call(HostModule.Realtime, w =>
    {
        w.WriteStartObject();
        w.WriteString("op", "purgeCache");
        w.WriteStartArray("tags");
        foreach (var tag in tags)
        {
            w.WriteStringValue(tag);
        }
        w.WriteEndArray();
        w.WriteStartArray("paths");
        foreach (var path in paths)
        {
            w.WriteStringValue(path);
        }
        w.WriteEndArray();
        w.WriteEndObject();
    });
}

public static class Telemetry
{
    public static T Span<T>(string name, Func<T> operation)
    {
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        var failed = true;
        try
        {
            var result = operation();
            failed = false;
            return result;
        }
        finally
        {
            RecordSpan(name, start, failed);
        }
    }

    internal static HostRawResult RecordSpan(string name, long start, bool failed)
    {
        var elapsed = (long)System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMicroseconds;
        return GuestAbi.Call(HostModule.Telemetry, w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "span");
            w.WriteString("name", name);
            w.WriteNumber("startAgoUs", elapsed);
            w.WriteNumber("durationUs", elapsed);
            if (failed)
            {
                w.WriteStartObject("attributes");
                w.WriteString("error", "true");
                w.WriteEndObject();
            }
            w.WriteEndObject();
        });
    }

    private static string ExceptionType(Exception exception) => exception switch
    {
        PlatformNotSupportedException => nameof(PlatformNotSupportedException),
        NotSupportedException => nameof(NotSupportedException),
        InvalidOperationException => nameof(InvalidOperationException),
        ArgumentNullException => nameof(ArgumentNullException),
        ArgumentOutOfRangeException => nameof(ArgumentOutOfRangeException),
        ArgumentException => nameof(ArgumentException),
        NullReferenceException => nameof(NullReferenceException),
        JsonException => nameof(JsonException),
        FormatException => nameof(FormatException),
        TimeoutException => nameof(TimeoutException),
        IOException => nameof(IOException),
        _ => exception.GetType().Name,
    };

    public static HostRawResult Capture(Exception exception, [CallerFilePath] string file = "",
        [CallerLineNumber] int line = 0, [CallerMemberName] string member = "") =>
        GuestAbi.Call(HostModule.Telemetry, w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "captureError");
            w.WriteString("type", ExceptionType(exception));
            w.WriteString("message", "Guest exception");
            w.WriteString("level", "error");
            w.WriteString("stack", $"at {member} in {Path.GetFileName(file)}:line {line}");
            w.WriteEndObject();
        });

    public static HostRawResult Metric(string name, double value, string kind = "count") =>
        GuestAbi.Call(HostModule.Telemetry, w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "metric");
            w.WriteString("name", name);
            w.WriteString("kind", kind);
            w.WriteNumber("value", value);
            w.WriteEndObject();
        });

    public static HostRawResult Event(string name) => GuestAbi.Call(HostModule.Telemetry, w =>
    {
        w.WriteStartObject();
        w.WriteString("op", "event");
        w.WriteString("name", name);
        w.WriteEndObject();
    });
}

internal sealed class GuestLogWriter : TextWriter
{
    public override Encoding Encoding => Encoding.UTF8;
    public override void WriteLine(string? value) => Host.Log.Info(value ?? "");
    public override void Write(string? value) => Host.Log.Info(value ?? "");
}
