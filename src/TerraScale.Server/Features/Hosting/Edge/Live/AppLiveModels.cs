using System.Buffers;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Data;
using TerraScale.Server.Features.Hosting.Rooms;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Edge.Live;

internal sealed record AppLiveWatchSpec(string Database, string Collection, FilterNode? Where);

internal sealed record AppLiveSpec(
    string RenderExport,
    IReadOnlyList<AppLiveWatchSpec> Watches,
    string? Room,
    JsonElement State,
    string? Share,
    JsonElement? Signals,
    string? Html,
    string? Selector)
{
    public string? GuestRoom { get; init; }
}

internal sealed record AppLiveInvalid(string Reason);

internal readonly union AppLiveParseResult(AppLiveSpec, AppLiveInvalid);

internal sealed record AppLiveWatchTarget(
    string BindingName,
    AppDataTarget Target,
    string Collection,
    FilterNode? Where,
    AppRowScope? RowScope = null);

internal readonly record struct AppLiveChangeItem(string Database, string Collection, string Id, string Op);

internal sealed record AppLiveRenderOutput(
    byte[] WireBytes,
    bool HasEvents,
    bool ShouldClose,
    bool HasState,
    JsonElement State);

internal readonly union AppLiveRenderParseResult(AppLiveRenderOutput, AppLiveInvalid);

internal readonly record struct AppLiveFrame(ReadOnlyMemory<byte> Bytes, bool CloseAfter, bool IsError = false);

internal readonly record struct AppLiveShareKey(
    string ProjectId,
    string AppName,
    string TenantId,
    string RenderExport,
    string ShareKey);

internal static class AppLiveDirectiveParser
{
    public const string Kind = "live";
    private const int MaxExportNameLength = 64;
    private const int MaxShareKeyLength = 256;
    private const int MaxSelectorLength = 512;

    private static readonly SearchValues<char> ExportTailChars =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789_");

    private static readonly JsonElement NullState = CreateNullElement();

    public static AppLiveParseResult ParseDirective(JsonElement directive, AppLiveOptions options)
    {
        if (directive.ValueKind != JsonValueKind.Object)
        {
            return new AppLiveInvalid("The live directive must be a JSON object.");
        }

        if (!directive.TryGetProperty("kind", out var kindProp)
            || kindProp.ValueKind != JsonValueKind.String
            || !string.Equals(kindProp.GetString(), Kind, StringComparison.Ordinal))
        {
            return new AppLiveInvalid("The directive kind must be 'live'.");
        }

        if (!directive.TryGetProperty("render", out var renderProp)
            || renderProp.ValueKind != JsonValueKind.String
            || renderProp.GetString() is not { } renderExport
            || !IsExportName(renderExport))
        {
            return new AppLiveInvalid("The live directive requires a valid render export name.");
        }

        var watches = Array.Empty<AppLiveWatchSpec>();
        if (directive.TryGetProperty("watch", out var watchProp) && watchProp.ValueKind != JsonValueKind.Null)
        {
            if (watchProp.ValueKind != JsonValueKind.Array)
            {
                return new AppLiveInvalid("watch must be an array.");
            }

            var count = watchProp.GetArrayLength();
            if (count > options.MaxWatchesPerStream)
            {
                return new AppLiveInvalid($"A live stream may watch at most {options.MaxWatchesPerStream} entries.");
            }

            if (count > 0)
            {
                var parsed = new AppLiveWatchSpec[count];
                var index = 0;
                foreach (var entry in watchProp.EnumerateArray())
                {
                    if (ParseWatchEntry(entry) is { } failure)
                    {
                        return failure;
                    }

                    parsed[index++] = ReadValidWatchEntry(entry);
                }

                watches = parsed;
            }
        }

        string? room = null;
        if (directive.TryGetProperty("room", out var roomProp) && roomProp.ValueKind != JsonValueKind.Null)
        {
            if (roomProp.ValueKind != JsonValueKind.String || roomProp.GetString() is not { } roomName || !RoomValidation.IsValidRoomName(roomName))
            {
                return new AppLiveInvalid("room must be a valid room name.");
            }

            room = roomName;
        }

        var state = NullState;
        if (directive.TryGetProperty("state", out var stateProp) && stateProp.ValueKind != JsonValueKind.Undefined)
        {
            if (ExceedsStateLimit(stateProp))
            {
                return new AppLiveInvalid("state exceeds the 16 KiB limit.");
            }

            state = stateProp.Clone();
        }

        string? share = null;
        if (directive.TryGetProperty("share", out var shareProp) && shareProp.ValueKind != JsonValueKind.Null)
        {
            if (shareProp.ValueKind != JsonValueKind.String
                || shareProp.GetString() is not { Length: > 0 and <= MaxShareKeyLength } shareValue
                || ContainsControl(shareValue))
            {
                return new AppLiveInvalid("share must be a non-empty string.");
            }

            share = shareValue;
        }

        JsonElement? signals = null;
        if (directive.TryGetProperty("signals", out var signalsProp) && signalsProp.ValueKind != JsonValueKind.Null)
        {
            if (signalsProp.ValueKind != JsonValueKind.Object)
            {
                return new AppLiveInvalid("signals must be a JSON object.");
            }

            signals = signalsProp.Clone();
        }

        string? html = null;
        if (directive.TryGetProperty("html", out var htmlProp) && htmlProp.ValueKind != JsonValueKind.Null)
        {
            if (htmlProp.ValueKind != JsonValueKind.String)
            {
                return new AppLiveInvalid("html must be a string.");
            }

            html = htmlProp.GetString();
        }

        string? selector = null;
        if (directive.TryGetProperty("selector", out var selectorProp) && selectorProp.ValueKind != JsonValueKind.Null)
        {
            if (selectorProp.ValueKind != JsonValueKind.String
                || selectorProp.GetString() is not { Length: > 0 and <= MaxSelectorLength } selectorValue
                || ContainsLineBreak(selectorValue))
            {
                return new AppLiveInvalid("selector must be a single-line string.");
            }

            selector = selectorValue;
        }

        return new AppLiveSpec(renderExport, watches, room, state, share, signals, html, selector);
    }

    public static AppLiveRenderParseResult ParseRenderOutput(JsonElement meta)
    {
        if (meta.ValueKind != JsonValueKind.Object)
        {
            return new AppLiveInvalid("Render output metadata must be a JSON object.");
        }

        var hasState = false;
        var state = NullState;
        if (meta.TryGetProperty("state", out var stateProp) && stateProp.ValueKind != JsonValueKind.Undefined)
        {
            if (ExceedsStateLimit(stateProp))
            {
                return new AppLiveInvalid("Render state exceeds the 16 KiB limit.");
            }

            hasState = true;
            state = stateProp.Clone();
        }

        if (!meta.TryGetProperty("events", out var eventsProp) || eventsProp.ValueKind == JsonValueKind.Null)
        {
            return new AppLiveRenderOutput([], HasEvents: false, ShouldClose: false, hasState, state);
        }

        if (eventsProp.ValueKind != JsonValueKind.Array)
        {
            return new AppLiveInvalid("Render output events must be an array.");
        }

        return AppLiveWire.EncodeRenderEvents(eventsProp, hasState, state);
    }

    public static bool IsExportName(string? value) =>
        value is { Length: >= 1 and <= MaxExportNameLength }
        && char.IsAsciiLetterLower(value[0])
        && (value.Length == 1 || value.AsSpan(1).IndexOfAnyExcept(ExportTailChars) < 0);

    public static bool ContainsLineBreak(string value) =>
        value.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0;

    public static bool ContainsControl(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsControl(value[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ExceedsStateLimit(JsonElement element) =>
        element.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
        && Encoding.UTF8.GetByteCount(element.GetRawText()) > AppPlatformLimits.MaxStateBytes;

    private static AppLiveInvalid? ParseWatchEntry(JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object)
        {
            return new AppLiveInvalid("Each watch entry must be an object.");
        }

        if (entry.TryGetProperty("database", out var dbProp) && dbProp.ValueKind != JsonValueKind.Null)
        {
            if (dbProp.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(dbProp.GetString()))
            {
                return new AppLiveInvalid("watch database must be a non-empty string.");
            }
        }

        if (!entry.TryGetProperty("collection", out var colProp)
            || colProp.ValueKind != JsonValueKind.String
            || colProp.GetString() is not { Length: > 0 } collection
            || !Identifiers.IsValidName(collection))
        {
            return new AppLiveInvalid("watch collection must be a valid collection name.");
        }

        if (entry.TryGetProperty("where", out var whereProp) && whereProp.ValueKind != JsonValueKind.Null)
        {
            if (whereProp.ValueKind != JsonValueKind.Object)
            {
                return new AppLiveInvalid("watch where must be a JSON object.");
            }

            try
            {
                _ = whereProp.Deserialize<FilterNode>(ServerJson.Options);
            }
            catch (Exception ex) when (ex is JsonException or FormatException or OverflowException or RequestShapeException)
            {
                return new AppLiveInvalid("watch where filter is invalid.");
            }
        }

        return null;
    }

    private static AppLiveWatchSpec ReadValidWatchEntry(JsonElement entry)
    {
        var database = entry.TryGetProperty("database", out var dbProp) && dbProp.ValueKind == JsonValueKind.String
            ? dbProp.GetString()!
            : AppDataTargets.DefaultBinding;
        var collection = entry.GetProperty("collection").GetString()!;
        FilterNode? where = null;
        if (entry.TryGetProperty("where", out var whereProp) && whereProp.ValueKind == JsonValueKind.Object)
        {
            where = whereProp.Deserialize<FilterNode>(ServerJson.Options);
        }

        return new AppLiveWatchSpec(database, collection, where);
    }

    private static JsonElement CreateNullElement()
    {
        using var doc = JsonDocument.Parse("null");
        return doc.RootElement.Clone();
    }
}

internal static class AppLiveFilter
{
    public static bool MatchesChange(FilterNode? where, string op, ReadOnlyMemory<byte> serializedPayloadUtf8)
    {
        if (where is null || !string.Equals(op, "insert", StringComparison.Ordinal) || serializedPayloadUtf8.IsEmpty)
        {
            return true;
        }

        try
        {
            using var doc = JsonDocument.Parse(serializedPayloadUtf8);
            var root = doc.RootElement;
            JsonElement data;
            if (root.TryGetProperty("document", out var document) && document.ValueKind == JsonValueKind.Object)
            {
                data = document.TryGetProperty("data", out var nested) && nested.ValueKind == JsonValueKind.Object
                    ? nested
                    : document;
            }
            else if (root.TryGetProperty("data", out var directData) && directData.ValueKind == JsonValueKind.Object)
            {
                data = directData;
            }
            else
            {
                return true;
            }

            return Evaluate(where, data) ?? true;
        }
        catch (JsonException)
        {
            return true;
        }
    }

    private static bool? Evaluate(FilterNode node, JsonElement data)
    {
        switch (node.Op)
        {
            case FilterOperator.And:
                if (node.Children is not { Count: > 0 } andChildren)
                {
                    return true;
                }

                bool? andResult = true;
                for (var i = 0; i < andChildren.Count; i++)
                {
                    var child = Evaluate(andChildren[i], data);
                    if (child == false)
                    {
                        return false;
                    }

                    if (child is null)
                    {
                        andResult = null;
                    }
                }

                return andResult;

            case FilterOperator.Or:
                if (node.Children is not { Count: > 0 } orChildren)
                {
                    return false;
                }

                bool? orResult = false;
                for (var i = 0; i < orChildren.Count; i++)
                {
                    var child = Evaluate(orChildren[i], data);
                    if (child == true)
                    {
                        return true;
                    }

                    if (child is null)
                    {
                        orResult = null;
                    }
                }

                return orResult;

            case FilterOperator.Not:
                if (node.Children is not { Count: 1 })
                {
                    return null;
                }

                var inner = Evaluate(node.Children[0], data);
                return inner is { } b ? !b : null;

            case FilterOperator.Eq:
                return node.Field is { } eqField && node.Value is { } eqVal
                    ? TryGetField(data, eqField, out var actual) ? EqualsJson(actual, eqVal) : eqVal.ValueKind == JsonValueKind.Null
                    : null;

            case FilterOperator.Neq:
                return node.Field is { } neqField && node.Value is { } neqVal
                    ? TryGetField(data, neqField, out var actualNeq) ? !EqualsJson(actualNeq, neqVal) : neqVal.ValueKind != JsonValueKind.Null
                    : null;

            case FilterOperator.In:
                if (node.Field is not { } inField || node.Value is not { ValueKind: JsonValueKind.Array } inArr)
                {
                    return null;
                }

                var hasIn = TryGetField(data, inField, out var inActual);
                foreach (var item in inArr.EnumerateArray())
                {
                    if (!hasIn && item.ValueKind == JsonValueKind.Null)
                    {
                        return true;
                    }

                    if (hasIn && EqualsJson(inActual, item))
                    {
                        return true;
                    }
                }

                return false;

            case FilterOperator.NotIn:
                if (node.Field is not { } notInField || node.Value is not { ValueKind: JsonValueKind.Array } notInArr)
                {
                    return null;
                }

                var hasNotIn = TryGetField(data, notInField, out var notInActual);
                foreach (var item in notInArr.EnumerateArray())
                {
                    if (!hasNotIn && item.ValueKind == JsonValueKind.Null)
                    {
                        return false;
                    }

                    if (hasNotIn && EqualsJson(notInActual, item))
                    {
                        return false;
                    }
                }

                return true;

            case FilterOperator.Exists:
                if (node.Field is not { } existsField || node.Value is not { ValueKind: JsonValueKind.True or JsonValueKind.False } existsVal)
                {
                    return null;
                }

                return TryGetField(data, existsField, out _) == existsVal.GetBoolean();

            case FilterOperator.IsNull:
                if (node.Field is not { } nullField || node.Value is not { ValueKind: JsonValueKind.True or JsonValueKind.False } nullVal)
                {
                    return null;
                }

                var isNull = !TryGetField(data, nullField, out var nullActual) || nullActual.ValueKind == JsonValueKind.Null;
                return isNull == nullVal.GetBoolean();

            default:
                return null;
        }
    }

    private static bool TryGetField(JsonElement root, string path, out JsonElement value)
    {
        var current = root;
        var span = path.AsSpan();
        while (span.Length > 0)
        {
            if (current.ValueKind != JsonValueKind.Object)
            {
                value = default;
                return false;
            }

            var dot = span.IndexOf('.');
            var segment = dot < 0 ? span : span[..dot];
            if (!current.TryGetProperty(segment, out current))
            {
                value = default;
                return false;
            }

            span = dot < 0 ? default : span[(dot + 1)..];
        }

        value = current;
        return true;
    }

    private static bool EqualsJson(JsonElement left, JsonElement right)
    {
        if (left.ValueKind != right.ValueKind)
        {
            return false;
        }

        return left.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.True or JsonValueKind.False => true,
            JsonValueKind.String => string.Equals(left.GetString(), right.GetString(), StringComparison.Ordinal),
            JsonValueKind.Number => left.TryGetInt64(out var li) && right.TryGetInt64(out var ri)
                ? li == ri
                : left.TryGetDouble(out var ld) && right.TryGetDouble(out var rd) && ld.Equals(rd),
            _ => string.Equals(left.GetRawText(), right.GetRawText(), StringComparison.Ordinal),
        };
    }
}
