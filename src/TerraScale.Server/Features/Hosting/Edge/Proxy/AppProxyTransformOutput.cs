using System.Text;
using System.Text.Json;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Edge.Proxy;

internal static class AppProxyTransformOutput
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    public static TransformOutputResult Parse(JsonElement meta, JsonElement? currentState, AppProxyOptions options)
    {
        if (meta.ValueKind != JsonValueKind.Object)
        {
            return HostFailure.Invalid("The transform output must be an object.");
        }

        var nextState = currentState;
        if (meta.TryGetProperty("state", out var stateEl))
        {
            var stateBytes = JsonSerializer.SerializeToUtf8Bytes(stateEl, HostingJson.Options);
            if (stateBytes.Length > AppPlatformLimits.MaxStateBytes)
            {
                return HostFailure.Limit("The transform state exceeded the size limit.");
            }

            nextState = stateEl.ValueKind == JsonValueKind.Null ? null : stateEl.Clone();
        }

        var done = false;
        if (meta.TryGetProperty("done", out var doneEl) && doneEl.ValueKind != JsonValueKind.Null)
        {
            if (doneEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return HostFailure.Invalid("The transform done field must be a boolean.");
            }

            done = doneEl.GetBoolean();
        }

        byte[] formatted = [];
        if (meta.TryGetProperty("events", out var eventsEl) && eventsEl.ValueKind != JsonValueKind.Null)
        {
            if (eventsEl.ValueKind != JsonValueKind.Array)
            {
                return HostFailure.Invalid("The transform events field must be an array.");
            }

            var count = eventsEl.GetArrayLength();
            if (count > options.MaxTransformOutputEvents)
            {
                return HostFailure.Limit("The transform emitted too many events for one input.");
            }

            if (count > 0)
            {
                using var output = new MemoryStream();
                foreach (var item in eventsEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        return HostFailure.Invalid("Each transform event must be an object.");
                    }

                    string? eventName = null;
                    if (item.TryGetProperty("event", out var nameEl) && nameEl.ValueKind != JsonValueKind.Null)
                    {
                        if (nameEl.ValueKind != JsonValueKind.String)
                        {
                            return HostFailure.Invalid("A transform event name must be a string.");
                        }

                        eventName = nameEl.GetString();
                        if (!IsSafeEventName(eventName, options.MaxEventNameBytes))
                        {
                            return HostFailure.Invalid("A transform event name is invalid.");
                        }
                    }

                    if (!item.TryGetProperty("data", out var dataEl))
                    {
                        return HostFailure.Invalid("Each transform event must include data.");
                    }

                    var dataText = dataEl.ValueKind == JsonValueKind.String
                        ? dataEl.GetString() ?? string.Empty
                        : dataEl.GetRawText();

                    WriteSseFrame(output, eventName, dataText);
                    if (output.Length > (long)options.MaxEventBytes * Math.Max(1, count))
                    {
                        return HostFailure.Limit("The transform output exceeded the size limit.");
                    }
                }

                formatted = output.ToArray();
            }
        }

        return new ParsedTransformOutput(formatted, nextState, done);
    }

    private static void WriteSseFrame(MemoryStream target, string? eventName, string data)
    {
        if (!string.IsNullOrEmpty(eventName))
        {
            target.Write("event: "u8);
            target.Write(Utf8.GetBytes(eventName));
            target.WriteByte((byte)'\n');
        }

        var span = data.AsSpan();
        while (true)
        {
            var nl = span.IndexOfAny('\r', '\n');
            if (nl < 0)
            {
                target.Write("data: "u8);
                target.Write(Utf8.GetBytes(span.ToString()));
                target.WriteByte((byte)'\n');
                break;
            }

            target.Write("data: "u8);
            target.Write(Utf8.GetBytes(span[..nl].ToString()));
            target.WriteByte((byte)'\n');
            if (span[nl] == '\r' && nl + 1 < span.Length && span[nl + 1] == '\n')
            {
                span = span[(nl + 2)..];
            }
            else
            {
                span = span[(nl + 1)..];
            }
        }

        target.WriteByte((byte)'\n');
    }

    private static bool IsSafeEventName(string? name, int maxBytes)
    {
        if (string.IsNullOrEmpty(name))
        {
            return true;
        }

        if (Utf8.GetByteCount(name) > maxBytes)
        {
            return false;
        }

        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (c < 0x20 || c == 0x7F)
            {
                return false;
            }
        }

        return true;
    }

    public static int MapHostingErrorStatus(HostingError error) =>
        error.Status switch
        {
            StatusCodes.Status503ServiceUnavailable => StatusCodes.Status503ServiceUnavailable,
            StatusCodes.Status504GatewayTimeout => StatusCodes.Status504GatewayTimeout,
            _ when error.Code.Contains("timeout", StringComparison.OrdinalIgnoreCase) => StatusCodes.Status504GatewayTimeout,
            _ => StatusCodes.Status502BadGateway,
        };

    public static string MapHostingErrorCode(HostingError error) =>
        error.Status switch
        {
            StatusCodes.Status503ServiceUnavailable => "unavailable",
            StatusCodes.Status504GatewayTimeout => "timeout",
            _ when error.Code.Contains("timeout", StringComparison.OrdinalIgnoreCase) => "timeout",
            _ => "upstream_failed",
        };

    internal sealed record TransformInput(string Event, string Data, long Index, JsonElement? State);

    internal sealed record ParsedTransformOutput(byte[] FormattedBytes, JsonElement? NextState, bool Done);

    internal readonly union TransformOutputResult(ParsedTransformOutput, HostFailure);
}
