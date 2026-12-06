using System.Text.Json;
using System.Text.Json.Nodes;
using TerraScale.Endpoints;
using TerraScale.Engine.Live;

namespace TerraScale.Server.Features.Live;

public sealed record LiveQueryUpdate(
    string Alias,
    LiveQuerySpec Spec,
    LiveQueryDelta? Delta,
    LiveQuerySnapshot? Previous,
    LiveQuerySnapshot? Current,
    LiveQueryError? Error,
    bool ErrorCleared);

public readonly union LiveDatastarOutcome(LiveDatastarFormatter, ApiBadRequest);

public sealed class LiveDatastarFormatter
{
    public const string FormatName = "datastar";

    private const string ErrorSuffix = "Error";
    private const int MaxSignalLength = 128;

    private readonly Dictionary<string, string[]> _signals;

    private LiveDatastarFormatter(Dictionary<string, string[]> signals) => _signals = signals;

    public static bool Requested(IQueryCollection query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return query.TryGetValue("format", out var format)
            && string.Equals(format.ToString(), FormatName, StringComparison.OrdinalIgnoreCase);
    }

    public static ApiBadRequest? ValidateFormat(IQueryCollection query)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!query.TryGetValue("format", out var format))
        {
            return null;
        }

        var value = format.ToString();
        return value.Length == 0 || string.Equals(value, "json", StringComparison.OrdinalIgnoreCase) || string.Equals(value, FormatName, StringComparison.OrdinalIgnoreCase)
            ? null
            : new ApiBadRequest($"format '{value}' is not supported; use json or datastar.", LiveRequestParser.ValidationCode);
    }

    public static LiveDatastarOutcome Create(LivePlan plan, string? signal)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var signals = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var query in plan.Queries)
        {
            if (query.Spec.DocumentId is null && query.Spec.Aggregate is null)
            {
                return Invalid(
                    $"Query '{query.Alias}' is a multi-row list; format=datastar supports scalars, aggregates and single documents only. Render lists with the server-side DatastarLiveList component or use the native JSON live stream.");
            }

            if (query.Resume is not null)
            {
                return Invalid("resume is not supported with format=datastar.");
            }

            var name = SignalName(plan.Queries.Count == 1 && signal is { Length: > 0 } ? signal : query.Alias);
            if (Segments(name) is not { } segments)
            {
                return Invalid($"Signal '{name}' must be dot-separated identifiers of letters, digits and '_' (at most {MaxSignalLength} characters).");
            }

            if (!names.Add(name))
            {
                return Invalid($"Signal '{name}' is used by more than one query.");
            }

            signals[query.Alias] = segments;
        }

        foreach (var name in names)
        {
            var errorName = name + ErrorSuffix;
            foreach (var other in names)
            {
                if (!ReferenceEquals(name, other)
                    && (other.StartsWith(name + ".", StringComparison.Ordinal)
                        || string.Equals(other, errorName, StringComparison.Ordinal)
                        || other.StartsWith(errorName + ".", StringComparison.Ordinal)))
                {
                    return Invalid($"Signals '{name}' and '{other}' overlap.");
                }
            }
        }

        return new LiveDatastarFormatter(signals);
    }

    public string? Build(IReadOnlyList<LiveQueryUpdate> updates)
    {
        ArgumentNullException.ThrowIfNull(updates);
        JsonObject? root = null;
        foreach (var update in updates)
        {
            if (!_signals.TryGetValue(update.Alias, out var path))
            {
                continue;
            }

            if (update.Error is { } error)
            {
                root ??= [];
                Set(root, path, null);
                Set(root, ErrorPath(path), ErrorNode(error));
                continue;
            }

            if (update.Current is not { } current || (update.Delta is null && !update.ErrorCleared))
            {
                continue;
            }

            root ??= [];
            if (update.ErrorCleared)
            {
                Set(root, ErrorPath(path), null);
            }

            Set(root, path, update.Spec.Aggregate is { } aggregate
                ? AggregateNode(current, aggregate.GroupBy is { Count: > 0 })
                : DocumentPatch(update.Delta, update.Previous, current));
        }

        return root is null ? null : LiveWire.Serialize(writer => root.WriteTo(writer));
    }

    private static string SignalName(string raw) => raw.StartsWith('_') ? raw : "_" + raw;

    private static string[]? Segments(string name)
    {
        if (name.Length > MaxSignalLength)
        {
            return null;
        }

        var segments = name.Split('.');
        foreach (var segment in segments)
        {
            if (segment.Length == 0 || char.IsAsciiDigit(segment[0]))
            {
                return null;
            }

            foreach (var ch in segment)
            {
                if (!char.IsAsciiLetterOrDigit(ch) && ch != '_')
                {
                    return null;
                }
            }
        }

        return segments;
    }

    private static string[] ErrorPath(string[] path)
    {
        var copy = (string[])path.Clone();
        copy[^1] += ErrorSuffix;
        return copy;
    }

    private static void Set(JsonObject root, IReadOnlyList<string> path, JsonNode? value)
    {
        var node = root;
        for (var i = 0; i < path.Count - 1; i++)
        {
            if (node[path[i]] is not JsonObject child)
            {
                child = [];
                node[path[i]] = child;
            }

            node = child;
        }

        node[path[^1]] = value;
    }

    private static JsonObject ErrorNode(LiveQueryError error) => new()
    {
        ["code"] = error.Code,
        ["message"] = error.Message,
        ["retryable"] = error.Retryable,
    };

    private static JsonNode? AggregateNode(LiveQuerySnapshot current, bool grouped)
    {
        var rows = current.AggregateRows ?? [];
        if (!grouped)
        {
            return rows.Count > 0 ? FieldsNode(rows[0]) : null;
        }

        var array = new JsonArray();
        foreach (var row in rows)
        {
            array.Add(FieldsNode(row));
        }

        return array;
    }

    private static JsonObject? DocumentPatch(LiveQueryDelta? delta, LiveQuerySnapshot? previous, LiveQuerySnapshot current)
    {
        var next = current.Rows.Count > 0 ? current.Rows[0] : null;
        var before = previous is { Rows.Count: > 0 } ? previous.Rows[0] : null;
        if (next is null)
        {
            return null;
        }

        if (delta is null || delta.Reset || before is null || !string.Equals(before.Id, next.Id, StringComparison.Ordinal))
        {
            return DocumentNode(next);
        }

        var patch = new JsonObject();
        foreach (var op in LiveFieldDiffer.DiffRow(before, next))
        {
            var (path, value) = PatchOf(op);
            if (!HasUnsafeSegment(path))
            {
                Set(patch, path, value);
            }
        }

        return patch;
    }

    private static bool HasUnsafeSegment(IReadOnlyList<string> path)
    {
        for (var i = 0; i < path.Count; i++)
        {
            if (IsUnsafeKey(path[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static (IReadOnlyList<string> Path, JsonNode? Value) PatchOf(LiveFieldOp op) => op switch
    {
        LiveFieldSet set => (set.Path, ValueNode(set.Value)),
        LiveFieldUnset unset => (unset.Path, null),
    };

    private static JsonObject DocumentNode(LiveRowSnapshot row) => new()
    {
        ["id"] = row.Id,
        ["createdAt"] = row.CreatedAt,
        ["updatedAt"] = row.UpdatedAt,
        ["data"] = FieldsNode(row.Data),
    };

    private static JsonObject FieldsNode(IReadOnlyDictionary<string, JsonElement> fields)
    {
        var node = new JsonObject();
        foreach (var (key, value) in fields)
        {
            if (IsUnsafeKey(key))
            {
                continue;
            }

            node[key] = ValueNode(value);
        }

        return node;
    }

    private static bool IsUnsafeKey(string key) =>
        string.Equals(key, "__proto__", StringComparison.Ordinal)
        || string.Equals(key, "constructor", StringComparison.Ordinal)
        || string.Equals(key, "prototype", StringComparison.Ordinal);

    private static JsonNode? ValueNode(JsonElement value) =>
        value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? null
        : value.ValueKind == JsonValueKind.Object ? SanitizeObject(value)
        : value.ValueKind == JsonValueKind.Array ? SanitizeArray(value)
        : JsonNode.Parse(value.GetRawText());

    private static JsonObject SanitizeObject(JsonElement element)
    {
        var obj = new JsonObject();
        foreach (var property in element.EnumerateObject())
        {
            if (!IsUnsafeKey(property.Name))
            {
                obj[property.Name] = ValueNode(property.Value);
            }
        }

        return obj;
    }

    private static JsonArray SanitizeArray(JsonElement element)
    {
        var array = new JsonArray();
        foreach (var item in element.EnumerateArray())
        {
            array.Add(ValueNode(item));
        }

        return array;
    }

    private static ApiBadRequest Invalid(string message) => new(message, LiveRequestParser.ValidationCode);
}
