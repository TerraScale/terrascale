using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Observe.Analytics;

namespace TerraScale.Server.Features.Hosting.Observe.Browser;

internal sealed record AppParsedBeaconEvent(
    string Type,
    string? Path,
    string? Referrer,
    string? Query,
    long DurationMs,
    double? LcpMs,
    double? InpMs,
    double? Cls,
    string? EventName,
    KeyValuePair<string, string>[]? Properties,
    string? ErrorMessage,
    string? ErrorType,
    string? ErrorStack,
    string? SourceFile,
    int? Line,
    int? Column,
    bool UnhandledRejection);

internal readonly record struct AppParsedBeacon(IReadOnlyList<AppParsedBeaconEvent> Events);

internal readonly record struct AppBeaconRejected(int StatusCode, string Code);

internal readonly union AppBeaconParseOutcome(AppParsedBeacon, AppBeaconRejected);

internal static class AppObserveBeaconParser
{
    public const int MaxBodyBytes = 8192;
    public const int MaxEventsPerBatch = 16;
    public const int MaxJsonDepth = 4;

    private static readonly JsonDocumentOptions ParseOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = MaxJsonDepth,
    };

    public static AppBeaconParseOutcome Parse(ReadOnlyMemory<byte> body)
    {
        if (body.IsEmpty || body.Length > MaxBodyBytes)
        {
            return new AppBeaconRejected(body.Length > MaxBodyBytes ? StatusCodes.Status413PayloadTooLarge : StatusCodes.Status400BadRequest, "invalid_payload");
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(body, ParseOptions);
        }
        catch (JsonException)
        {
            return new AppBeaconRejected(StatusCodes.Status400BadRequest, "invalid_json");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new AppBeaconRejected(StatusCodes.Status400BadRequest, "invalid_payload");
            }

            if (root.TryGetProperty("e", out var batch))
            {
                var propCount = 0;
                foreach (var _ in root.EnumerateObject())
                {
                    propCount++;
                }

                if (propCount != 1 || batch.ValueKind != JsonValueKind.Array)
                {
                    return new AppBeaconRejected(StatusCodes.Status400BadRequest, "invalid_field");
                }

                var len = batch.GetArrayLength();
                if (len is 0 or > MaxEventsPerBatch)
                {
                    return new AppBeaconRejected(StatusCodes.Status400BadRequest, "invalid_batch");
                }

                var events = new List<AppParsedBeaconEvent>(len);
                foreach (var item in batch.EnumerateArray())
                {
                    if (!TryParseEvent(item, out var parsed))
                    {
                        return new AppBeaconRejected(StatusCodes.Status400BadRequest, "invalid_event");
                    }

                    events.Add(parsed);
                }

                return new AppParsedBeacon(events);
            }

            if (!TryParseEvent(root, out var single))
            {
                return new AppBeaconRejected(StatusCodes.Status400BadRequest, "invalid_event");
            }

            return new AppParsedBeacon([single]);
        }
    }

    private static bool TryParseEvent(JsonElement obj, out AppParsedBeaconEvent parsed)
    {
        parsed = null!;
        if (obj.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (!obj.TryGetProperty("t", out var typeEl) || typeEl.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var type = typeEl.GetString();
        return type switch
        {
            "pv" => TryParsePageView(obj, out parsed),
            "lv" => TryParseLeave(obj, out parsed),
            "vt" => TryParseVitals(obj, out parsed),
            "ev" => TryParseCustomEvent(obj, out parsed),
            "er" => TryParseError(obj, out parsed),
            _ => false,
        };
    }

    private static bool TryParsePageView(JsonElement obj, out AppParsedBeaconEvent parsed)
    {
        parsed = null!;
        string? path = null;
        string? referrer = null;
        string? query = null;

        foreach (var prop in obj.EnumerateObject())
        {
            switch (prop.Name)
            {
                case "t":
                    break;
                case "p":
                    if (prop.Value.ValueKind != JsonValueKind.String)
                    {
                        return false;
                    }
                    path = prop.Value.GetString();
                    if (path is null || path.Length > 512)
                    {
                        return false;
                    }
                    break;
                case "r":
                    if (prop.Value.ValueKind != JsonValueKind.String)
                    {
                        return false;
                    }
                    referrer = prop.Value.GetString();
                    if (referrer is not null && referrer.Length > 512)
                    {
                        return false;
                    }
                    break;
                case "q":
                    if (prop.Value.ValueKind != JsonValueKind.String)
                    {
                        return false;
                    }
                    query = prop.Value.GetString();
                    if (query is not null && query.Length > 512)
                    {
                        return false;
                    }
                    break;
                default:
                    return false;
            }
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        parsed = new AppParsedBeaconEvent("pv", path, referrer, query, 0, null, null, null, null, null, null, null, null, null, null, null, false);
        return true;
    }

    private static bool TryParseLeave(JsonElement obj, out AppParsedBeaconEvent parsed)
    {
        parsed = null!;
        string? path = null;
        long duration = -1;

        foreach (var prop in obj.EnumerateObject())
        {
            switch (prop.Name)
            {
                case "t":
                    break;
                case "p":
                    if (prop.Value.ValueKind != JsonValueKind.String)
                    {
                        return false;
                    }
                    path = prop.Value.GetString();
                    if (path is null || path.Length > 512)
                    {
                        return false;
                    }
                    break;
                case "d":
                    if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetInt64(out duration))
                    {
                        return false;
                    }
                    if (duration < 0 || duration > AppAnalyticsConfig.MaxTimeOnPageMs)
                    {
                        return false;
                    }
                    break;
                default:
                    return false;
            }
        }

        if (string.IsNullOrWhiteSpace(path) || duration < 0)
        {
            return false;
        }

        parsed = new AppParsedBeaconEvent("lv", path, null, null, duration, null, null, null, null, null, null, null, null, null, null, null, false);
        return true;
    }

    private static bool TryParseVitals(JsonElement obj, out AppParsedBeaconEvent parsed)
    {
        parsed = null!;
        string? path = null;
        double? lcp = null;
        double? inp = null;
        double? cls = null;

        foreach (var prop in obj.EnumerateObject())
        {
            switch (prop.Name)
            {
                case "t":
                    break;
                case "p":
                    if (prop.Value.ValueKind != JsonValueKind.String)
                    {
                        return false;
                    }
                    path = prop.Value.GetString();
                    if (path is not null && path.Length > 512)
                    {
                        return false;
                    }
                    break;
                case "lcp":
                    if (!TryReadFinite(prop.Value, 0, AppVitalHistogram.LcpMaxValue, out var lcpVal))
                    {
                        return false;
                    }
                    lcp = lcpVal;
                    break;
                case "inp":
                    if (!TryReadFinite(prop.Value, 0, AppVitalHistogram.InpMaxValue, out var inpVal))
                    {
                        return false;
                    }
                    inp = inpVal;
                    break;
                case "cls":
                    if (!TryReadFinite(prop.Value, 0, AppVitalHistogram.ClsMaxValue, out var clsVal))
                    {
                        return false;
                    }
                    cls = clsVal;
                    break;
                default:
                    return false;
            }
        }

        if (lcp is null && inp is null && cls is null)
        {
            return false;
        }

        parsed = new AppParsedBeaconEvent("vt", path, null, null, 0, lcp, inp, cls, null, null, null, null, null, null, null, null, false);
        return true;
    }

    private static bool TryParseCustomEvent(JsonElement obj, out AppParsedBeaconEvent parsed)
    {
        parsed = null!;
        string? name = null;
        KeyValuePair<string, string>[]? props = null;

        foreach (var prop in obj.EnumerateObject())
        {
            switch (prop.Name)
            {
                case "t":
                    break;
                case "n":
                    if (prop.Value.ValueKind != JsonValueKind.String)
                    {
                        return false;
                    }
                    name = prop.Value.GetString();
                    if (!AppAnalyticsPrivacy.IsValidEventName(name))
                    {
                        return false;
                    }
                    break;
                case "pr":
                    if (!TryParseProps(prop.Value, out props))
                    {
                        return false;
                    }
                    break;
                default:
                    return false;
            }
        }

        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        parsed = new AppParsedBeaconEvent("ev", null, null, null, 0, null, null, null, name, props, null, null, null, null, null, null, false);
        return true;
    }

    private static bool TryParseProps(JsonElement el, out KeyValuePair<string, string>[]? props)
    {
        props = null;
        if (el.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var list = new List<KeyValuePair<string, string>>();
        foreach (var prop in el.EnumerateObject())
        {
            if (list.Count >= AppAnalyticsConfig.MaxPropKeysPerEvent)
            {
                return false;
            }

            if (!AppAnalyticsPrivacy.IsValidPropKey(prop.Name))
            {
                return false;
            }

            string? rawValue = prop.Value.ValueKind switch
            {
                JsonValueKind.String => prop.Value.GetString(),
                JsonValueKind.Number => prop.Value.GetRawText(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => null,
            };
            if (rawValue is null || rawValue.Length > 256)
            {
                return false;
            }

            if (!AppLogScrubber.IsSecretFieldName(prop.Name))
            {
                list.Add(new KeyValuePair<string, string>(prop.Name, AppLogScrubber.SanitizeMessage(rawValue, AppAnalyticsPrivacy.MaxPropValueLength)));
            }
        }

        props = list.Count == 0 ? null : [.. list];
        return true;
    }

    private static bool TryParseError(JsonElement obj, out AppParsedBeaconEvent parsed)
    {
        parsed = null!;
        string? message = null;
        string? type = null;
        string? stack = null;
        string? file = null;
        string? path = null;
        int? line = null;
        int? col = null;
        var unhandled = false;

        foreach (var prop in obj.EnumerateObject())
        {
            switch (prop.Name)
            {
                case "t":
                    break;
                case "m":
                    if (prop.Value.ValueKind != JsonValueKind.String)
                    {
                        return false;
                    }
                    message = prop.Value.GetString();
                    if (string.IsNullOrEmpty(message) || message.Length > 1024)
                    {
                        return false;
                    }
                    break;
                case "y":
                    if (prop.Value.ValueKind != JsonValueKind.String)
                    {
                        return false;
                    }
                    type = prop.Value.GetString();
                    if (type is not null && type.Length > 64)
                    {
                        return false;
                    }
                    break;
                case "s":
                    if (prop.Value.ValueKind != JsonValueKind.String)
                    {
                        return false;
                    }
                    stack = prop.Value.GetString();
                    if (stack is not null && stack.Length > 2048)
                    {
                        return false;
                    }
                    break;
                case "f":
                    if (prop.Value.ValueKind != JsonValueKind.String)
                    {
                        return false;
                    }
                    file = prop.Value.GetString();
                    if (file is not null && file.Length > 256)
                    {
                        return false;
                    }
                    break;
                case "p":
                    if (prop.Value.ValueKind != JsonValueKind.String)
                    {
                        return false;
                    }
                    path = prop.Value.GetString();
                    if (path is not null && path.Length > 512)
                    {
                        return false;
                    }
                    break;
                case "l":
                    if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetInt32(out var lVal) || lVal < 0 || lVal > 1_000_000)
                    {
                        return false;
                    }
                    line = lVal;
                    break;
                case "c":
                    if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetInt32(out var cVal) || cVal < 0 || cVal > 1_000_000)
                    {
                        return false;
                    }
                    col = cVal;
                    break;
                case "u":
                    if (prop.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    {
                        return false;
                    }
                    unhandled = prop.Value.GetBoolean();
                    break;
                default:
                    return false;
            }
        }

        if (string.IsNullOrEmpty(message))
        {
            return false;
        }

        parsed = new AppParsedBeaconEvent(
            "er",
            path,
            null,
            null,
            0,
            null,
            null,
            null,
            null,
            null,
            message,
            type,
            stack,
            file,
            line,
            col,
            unhandled);
        return true;
    }

    private static bool TryReadFinite(JsonElement el, double min, double max, out double value)
    {
        value = 0;
        if (el.ValueKind != JsonValueKind.Number || !el.TryGetDouble(out var parsed))
        {
            return false;
        }

        if (!double.IsFinite(parsed) || parsed < min || parsed > max)
        {
            return false;
        }

        value = parsed;
        return true;
    }

    public static string FormatNumber(double value) => value.ToString(CultureInfo.InvariantCulture);
}
