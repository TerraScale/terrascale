using System.Buffers;
using System.Collections.Frozen;
using System.Text;
using System.Text.Json;
using TerraScale.Endpoints.Datastar;
using TerraScale.Hosting;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Edge.Live;

internal static class AppLiveWire
{
    private const int MaxCustomEventNameLength = 128;
    private const int MaxSelectorLength = 512;

    private static readonly FrozenSet<string> ValidPatchModes = FrozenSet.Create(
        StringComparer.Ordinal,
        "outer", "inner", "replace", "prepend", "append", "before", "after", "remove");

    public static readonly ReadOnlyMemory<byte> OpenComment = ": open\n\n"u8.ToArray();
    public static readonly ReadOnlyMemory<byte> HeartbeatComment = ": heartbeat\n\n"u8.ToArray();

    public static byte[] EncodeInitial(JsonElement? signals, string? html, string? selector, out byte[] signalsWire, out byte[] htmlWire)
    {
        signalsWire = [];
        htmlWire = [];

        if (signals is null && string.IsNullOrEmpty(html))
        {
            return [];
        }

        var buffer = new ArrayBufferWriter<byte>(256);
        if (signals is { } sig)
        {
            var start = buffer.WrittenCount;
            WriteSignalsEvent(buffer, sig);
            signalsWire = buffer.WrittenSpan[start..].ToArray();
        }

        if (!string.IsNullOrEmpty(html))
        {
            var start = buffer.WrittenCount;
            WriteElementsEvent(buffer, html, selector, "outer");
            htmlWire = buffer.WrittenSpan[start..].ToArray();
        }

        return buffer.WrittenSpan.ToArray();
    }

    public static AppLiveRenderParseResult EncodeRenderEvents(JsonElement eventsArray, bool hasState, JsonElement state)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        var hasEvents = false;
        var shouldClose = false;

        foreach (var item in eventsArray.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                return new AppLiveInvalid("Each render event must be an object.");
            }

            if (!item.TryGetProperty("type", out var typeProp) || typeProp.ValueKind != JsonValueKind.String || typeProp.GetString() is not { } type)
            {
                return new AppLiveInvalid("Each render event requires a type string.");
            }

            switch (type)
            {
                case "elements":
                {
                    var mode = "outer";
                    if (item.TryGetProperty("mode", out var modeProp) && modeProp.ValueKind != JsonValueKind.Null)
                    {
                        if (modeProp.ValueKind != JsonValueKind.String || modeProp.GetString() is not { } modeVal || !ValidPatchModes.Contains(modeVal))
                        {
                            return new AppLiveInvalid("Invalid elements patch mode.");
                        }

                        mode = modeVal;
                    }

                    string? selector = null;
                    if (item.TryGetProperty("selector", out var selProp) && selProp.ValueKind != JsonValueKind.Null)
                    {
                        if (selProp.ValueKind != JsonValueKind.String
                            || selProp.GetString() is not { Length: > 0 and <= MaxSelectorLength } selVal
                            || AppLiveDirectiveParser.ContainsLineBreak(selVal))
                        {
                            return new AppLiveInvalid("Invalid elements selector.");
                        }

                        selector = selVal;
                    }

                    if (selector is null && mode is not ("outer" or "replace"))
                    {
                        return new AppLiveInvalid("Elements mode requires a selector.");
                    }

                    string? html = null;
                    if (item.TryGetProperty("html", out var htmlProp) && htmlProp.ValueKind != JsonValueKind.Null)
                    {
                        if (htmlProp.ValueKind != JsonValueKind.String)
                        {
                            return new AppLiveInvalid("Elements html must be a string.");
                        }

                        html = htmlProp.GetString();
                    }

                    if (mode != "remove" && html is null)
                    {
                        return new AppLiveInvalid("Elements event requires html.");
                    }

                    WriteElementsEvent(buffer, html ?? string.Empty, selector, mode);
                    hasEvents = true;
                    break;
                }
                case "signals":
                {
                    if (!item.TryGetProperty("signals", out var sigProp) || sigProp.ValueKind != JsonValueKind.Object)
                    {
                        return new AppLiveInvalid("Signals event requires a signals object.");
                    }

                    WriteSignalsEvent(buffer, sigProp);
                    hasEvents = true;
                    break;
                }
                case "event":
                {
                    if (!item.TryGetProperty("name", out var nameProp)
                        || nameProp.ValueKind != JsonValueKind.String
                        || nameProp.GetString() is not { Length: > 0 and <= MaxCustomEventNameLength } name
                        || AppLiveDirectiveParser.ContainsControl(name))
                    {
                        return new AppLiveInvalid("Custom event requires a valid name.");
                    }

                    var hasData = item.TryGetProperty("data", out var dataProp) && dataProp.ValueKind != JsonValueKind.Undefined;
                    WriteCustomEvent(buffer, name, hasData ? dataProp : null);
                    hasEvents = true;
                    break;
                }
                case "redirect":
                {
                    if (!item.TryGetProperty("url", out var urlProp)
                        || urlProp.ValueKind != JsonValueKind.String
                        || urlProp.GetString() is not { } url
                        || !DatastarWriter.IsSafeRedirect(url))
                    {
                        return new AppLiveInvalid("Redirect event requires a safe relative or http(s) URL.");
                    }

                    var script = $"<script data-effect=\"el.remove()\">window.location.assign(\"{JsonEncodedText.Encode(url)}\");</script>";
                    WriteElementsEvent(buffer, script, "body", "append");
                    hasEvents = true;
                    break;
                }
                case "close":
                {
                    shouldClose = true;
                    break;
                }
                default:
                    return new AppLiveInvalid("Unknown render event type.");
            }
        }

        return new AppLiveRenderOutput(buffer.WrittenSpan.ToArray(), hasEvents, shouldClose, hasState, state);
    }

    public static byte[] EncodeErrorEvent(string code, string message, bool retryable)
    {
        var buffer = new ArrayBufferWriter<byte>(128);
        WriteAscii(buffer, "event: error\ndata: "u8);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("code"u8, code);
            writer.WriteString("message"u8, message);
            writer.WriteBoolean("retryable"u8, retryable);
            writer.WriteEndObject();
        }

        WriteAscii(buffer, "\n\n"u8);
        return buffer.WrittenSpan.ToArray();
    }

    public static byte[] EncodeTerminationEvent(string eventType, string reason, TimeSpan? retry = null)
    {
        var buffer = new ArrayBufferWriter<byte>(128);
        WriteAscii(buffer, "event: "u8);
        WriteUtf8(buffer, eventType);
        WriteAscii(buffer, "\n"u8);
        if (retry is { } delay && delay > TimeSpan.Zero)
        {
            WriteAscii(buffer, "retry: "u8);
            WriteUtf8(buffer, ((long)delay.TotalMilliseconds).ToString(System.Globalization.CultureInfo.InvariantCulture));
            WriteAscii(buffer, "\n"u8);
        }

        WriteAscii(buffer, "data: "u8);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("reason"u8, reason);
            writer.WriteEndObject();
        }

        WriteAscii(buffer, "\n\n"u8);
        return buffer.WrittenSpan.ToArray();
    }

    public static JsonElement BuildRenderInput(
        string eventKind,
        IReadOnlyList<AppLiveChangeItem>? changes,
        AppRoomMessage? message,
        JsonElement state,
        AppCaller? user,
        AppTenant? tenant,
        string path,
        string query,
        string version,
        string? room = null)
    {
        var buffer = new ArrayBufferWriter<byte>(512);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("event"u8, eventKind);
            if (room is not null)
            {
                writer.WriteString("room"u8, room);
            }

            if (changes is not null)
            {
                writer.WritePropertyName("changes"u8);
                writer.WriteStartArray();
                for (var i = 0; i < changes.Count; i++)
                {
                    var item = changes[i];
                    writer.WriteStartObject();
                    writer.WriteString("database"u8, item.Database);
                    writer.WriteString("collection"u8, item.Collection);
                    writer.WriteString("id"u8, item.Id);
                    writer.WriteString("op"u8, item.Op);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            if (message is not null)
            {
                writer.WritePropertyName("message"u8);
                writer.WriteStartObject();
                writer.WriteString("event"u8, message.Name);
                writer.WritePropertyName("data"u8);
                if (message.Data.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
                {
                    writer.WriteNullValue();
                }
                else
                {
                    message.Data.WriteTo(writer);
                }

                writer.WriteEndObject();
            }

            writer.WritePropertyName("state"u8);
            if (state.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            {
                writer.WriteNullValue();
            }
            else
            {
                state.WriteTo(writer);
            }

            writer.WritePropertyName("user"u8);
            if (user is null)
            {
                writer.WriteNullValue();
            }
            else
            {
                writer.WriteStartObject();
                writer.WriteString("id"u8, user.Id);
                if (user.Email is { Length: > 0 } email)
                {
                    writer.WriteString("email"u8, email);
                }

                writer.WriteEndObject();
            }

            writer.WritePropertyName("tenant"u8);
            if (tenant is null)
            {
                writer.WriteNullValue();
            }
            else
            {
                writer.WriteStartObject();
                writer.WriteString("id"u8, tenant.Id);
                writer.WriteString("externalId"u8, tenant.ExternalId);
                if (tenant.Slug is { Length: > 0 } slug)
                {
                    writer.WriteString("slug"u8, slug);
                }

                writer.WriteEndObject();
            }

            writer.WriteString("path"u8, path);
            writer.WriteString("query"u8, query);
            writer.WriteString("version"u8, version);
            writer.WriteEndObject();
        }

        using var doc = JsonDocument.Parse(buffer.WrittenMemory);
        return doc.RootElement.Clone();
    }

    private static void WriteElementsEvent(ArrayBufferWriter<byte> buffer, string html, string? selector, string mode)
    {
        WriteAscii(buffer, "event: datastar-patch-elements\n"u8);
        if (selector is { Length: > 0 })
        {
            WriteAscii(buffer, "data: selector "u8);
            WriteUtf8(buffer, selector);
            WriteAscii(buffer, "\n"u8);
        }

        if (!string.Equals(mode, "outer", StringComparison.Ordinal))
        {
            WriteAscii(buffer, "data: mode "u8);
            WriteUtf8(buffer, mode);
            WriteAscii(buffer, "\n"u8);
        }

        if (!string.Equals(mode, "remove", StringComparison.Ordinal) && html.Length > 0)
        {
            WritePrefixedLines(buffer, "data: elements "u8, html.AsSpan());
        }

        WriteAscii(buffer, "\n"u8);
    }

    private static void WriteSignalsEvent(ArrayBufferWriter<byte> buffer, JsonElement signals)
    {
        WriteAscii(buffer, "event: datastar-patch-signals\ndata: signals "u8);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            signals.WriteTo(writer);
        }

        WriteAscii(buffer, "\n\n"u8);
    }

    private static void WriteCustomEvent(ArrayBufferWriter<byte> buffer, string name, JsonElement? data)
    {
        WriteAscii(buffer, "event: "u8);
        WriteUtf8(buffer, name);
        WriteAscii(buffer, "\n"u8);

        if (data is null)
        {
            WriteAscii(buffer, "data: \n\n"u8);
            return;
        }

        var element = data.Value;
        if (element.ValueKind == JsonValueKind.String)
        {
            var text = element.GetString() ?? string.Empty;
            if (text.Length == 0)
            {
                WriteAscii(buffer, "data: \n\n"u8);
            }
            else
            {
                WritePrefixedLines(buffer, "data: "u8, text.AsSpan());
                WriteAscii(buffer, "\n"u8);
            }

            return;
        }

        WriteAscii(buffer, "data: "u8);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            element.WriteTo(writer);
        }

        WriteAscii(buffer, "\n\n"u8);
    }

    private static void WritePrefixedLines(ArrayBufferWriter<byte> buffer, ReadOnlySpan<byte> prefix, ReadOnlySpan<char> text)
    {
        var remaining = text;
        while (true)
        {
            var nl = remaining.IndexOfAny('\r', '\n');
            var line = nl < 0 ? remaining : remaining[..nl];
            WriteAscii(buffer, prefix);
            WriteUtf8(buffer, line);
            WriteAscii(buffer, "\n"u8);
            if (nl < 0)
            {
                return;
            }

            var advance = remaining[nl] == '\r' && nl + 1 < remaining.Length && remaining[nl + 1] == '\n' ? 2 : 1;
            remaining = remaining[(nl + advance)..];
        }
    }

    private static void WriteAscii(ArrayBufferWriter<byte> buffer, ReadOnlySpan<byte> bytes)
    {
        var dest = buffer.GetSpan(bytes.Length);
        bytes.CopyTo(dest);
        buffer.Advance(bytes.Length);
    }

    private static void WriteUtf8(ArrayBufferWriter<byte> buffer, ReadOnlySpan<char> text)
    {
        if (text.IsEmpty)
        {
            return;
        }

        var max = Encoding.UTF8.GetMaxByteCount(text.Length);
        var dest = buffer.GetSpan(max);
        var written = Encoding.UTF8.GetBytes(text, dest);
        buffer.Advance(written);
    }
}
