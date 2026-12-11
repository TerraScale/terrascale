using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace TerraScale.TearHost;

public sealed class ProtocolErrorException(string message, long? id) : Exception(message)
{
    public long? Id { get; } = id;
}

public sealed class AssertFailureException(
    string name,
    string message,
    string? expected = null,
    string? observed = null) : Exception(message)
{
    public string Name { get; } = name;

    public string? Expected { get; } = expected;

    public string? Observed { get; } = observed;

    public string? Phase { get; set; }
}

public sealed class DefectException(string message) : Exception(message);

public sealed record TearRequest
{
    public required long Id { get; init; }

    public required string Op { get; init; }

    public string? Test { get; init; }

    public ulong Seed { get; init; }

    public ulong NowNs { get; init; }

    public string[] Nodes { get; init; } = [];

    public string DataDir { get; init; } = string.Empty;

    public string? Bug { get; init; }

    public bool Restart { get; init; }

    public string? Node { get; init; }

    public JsonElement Action { get; init; }

    public bool HasAction { get; init; }

    internal long RuntimeCalls { get; init; } = 1;

    public bool HasDeliver { get; init; }
}

public static class Protocol
{
    internal const long MaxSafeInteger = 9_007_199_254_740_991;

    public static bool IsDecimalU64String(string value)
    {
        if (value.Length == 0)
        {
            return false;
        }

        if (value.Length > 1 && value[0] == '0')
        {
            return false;
        }

        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }

    public static TearRequest Decode(string line)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(line);
        }
        catch (JsonException ex)
        {
            throw new ProtocolErrorException("invalid JSON: " + ex.Message, null);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new ProtocolErrorException("frame must be a JSON object", null);
            }

            var id = ReadId(root);
            var reader = new Reader(id);
            if (!root.TryGetProperty("v", out var version) || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out var v) || v != 4)
            {
                throw new ProtocolErrorException("unsupported protocol version (expected 4)", id);
            }

            var op = reader.Str(root, "op");
            var head = new[] { "v", "id", "op" };
            return op switch
            {
                "describe" => Describe(reader, root, head),
                "open" => Open(reader, root, head),
                "act" => Act(reader, root, head),
                "choices" => ChoicesOrCheck(reader, root, head, "choices"),
                "turn" => Turn(reader, root, head),
                "settle" => NodeClock(reader, root, head, "settle"),
                "evict" => NodeClock(reader, root, head, "evict"),
                "check" => ChoicesOrCheck(reader, root, head, "check"),
                "reply" => Reply(reader, root, head),
                "close" => Close(reader, root, head),
                _ => throw new ProtocolErrorException("unknown op: " + op, id),
            };
        }
    }

    public static string EncodeOk(long id, JsonElement? result, bool hasResult, string? nodeName, ulong? nowNs = null)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("v", 4);
            writer.WriteNumber("id", id);
            writer.WriteBoolean("ok", true);
            if (hasResult)
            {
                writer.WritePropertyName("result");
                if (result is { } value)
                {
                    value.WriteTo(writer);
                }
                else
                {
                    writer.WriteNullValue();
                }
            }

            WriteCommon(writer, nodeName, nowNs);
            writer.WriteEndObject();
            writer.Flush();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static string EncodeError(long id, string kind, string message, AssertFailureException? failure, string? phase, string? nodeName, ulong? nowNs = null)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("v", 4);
            writer.WriteNumber("id", id);
            writer.WriteBoolean("ok", false);
            writer.WritePropertyName("error");
            writer.WriteStartObject();
            writer.WriteString("kind", kind);
            writer.WriteString("message", message);
            var effectivePhase = phase ?? failure?.Phase;
            if (effectivePhase is not null)
            {
                writer.WriteString("phase", effectivePhase);
            }

            if (failure is not null)
            {
                writer.WritePropertyName("failure");
                writer.WriteStartObject();
                writer.WriteString("name", failure.Name);
                writer.WriteString("message", failure.Message);
                if (failure.Expected is not null)
                {
                    writer.WriteString("expected", failure.Expected);
                }

                if (failure.Observed is not null)
                {
                    writer.WriteString("observed", failure.Observed);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
            WriteCommon(writer, nodeName, nowNs);
            writer.WriteEndObject();
            writer.Flush();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteCommon(Utf8JsonWriter writer, string? nodeName, ulong? nowNs)
    {
        writer.WriteBoolean("idle", true);
        writer.WritePropertyName("out");
        writer.WriteStartArray();
        writer.WriteEndArray();
        writer.WriteNull("nextTimerNs");
        writer.WritePropertyName("timers");
        writer.WriteStartObject();
        if (nodeName is not null)
        {
            writer.WriteNull(nodeName);
        }

        writer.WriteEndObject();
        writer.WritePropertyName("events");
        writer.WriteStartArray();
        writer.WriteEndArray();
        writer.WritePropertyName("done");
        writer.WriteStartArray();
        writer.WriteEndArray();
        writer.WritePropertyName("decisions");
        writer.WriteStartObject();
        writer.WritePropertyName("platform");
        WriteEmptyLog(writer);
        writer.WritePropertyName("runtime");
        WriteEmptyLog(writer);
        writer.WriteEndObject();
        writer.WritePropertyName("nodes");
        writer.WriteStartArray();
        writer.WriteEndArray();
        if (nodeName is not null && nowNs is { } now)
        {
            writer.WriteString("nowNs", now.ToString(CultureInfo.InvariantCulture));
        }
    }

    private static void WriteEmptyLog(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WritePropertyName("decisions");
        writer.WriteStartArray();
        writer.WriteEndArray();
        writer.WriteNumber("forced", 0);
        writer.WriteEndObject();
    }

    private static TearRequest Describe(Reader reader, JsonElement root, string[] head)
    {
        reader.Keys(root, head);
        return new TearRequest { Id = reader.Id, Op = "describe" };
    }

    private static TearRequest Close(Reader reader, JsonElement root, string[] head)
    {
        reader.Keys(root, head);
        return new TearRequest { Id = reader.Id, Op = "close" };
    }

    private static TearRequest Open(Reader reader, JsonElement root, string[] head)
    {
        reader.Keys(root, [.. head, "test", "seed", "nowNs", "nodes", "urls", "dataDir", "sharedDir", "recordDir", "bug", "restart"]);
        var nodes = reader.Strings(root, "nodes");
        if (new HashSet<string>(nodes, StringComparer.Ordinal).Count != nodes.Length)
        {
            reader.Fail("'nodes' has duplicates");
        }

        _ = reader.StringMap(root, "urls");
        if (root.TryGetProperty("sharedDir", out _))
        {
            _ = reader.Str(root, "sharedDir");
        }

        if (root.TryGetProperty("recordDir", out _))
        {
            _ = reader.Str(root, "recordDir");
        }

        return new TearRequest
        {
            Id = reader.Id,
            Op = "open",
            Test = root.TryGetProperty("test", out _) ? reader.NonEmpty(root, "test") : null,
            Seed = reader.U64(root, "seed"),
            NowNs = reader.U64(root, "nowNs"),
            Nodes = nodes,
            DataDir = reader.Str(root, "dataDir"),
            Bug = reader.StrOrNull(root, "bug"),
            Restart = reader.Bool(root, "restart"),
        };
    }

    private static TearRequest Act(Reader reader, JsonElement root, string[] head)
    {
        reader.Keys(root, [.. head, "node", "nowNs", "action", "schedules"]);
        var action = reader.Has(root, "action").Clone();
        return new TearRequest
        {
            Id = reader.Id,
            Op = "act",
            Node = reader.NonEmpty(root, "node"),
            NowNs = reader.U64(root, "nowNs"),
            Action = action,
            HasAction = true,
            RuntimeCalls = ReadSchedules(reader, root) ?? 1,
        };
    }

    private static TearRequest ChoicesOrCheck(Reader reader, JsonElement root, string[] head, string op)
    {
        reader.Keys(root, [.. head, "nowNs", "calls"]);
        ReadCalls(reader, root);
        return new TearRequest { Id = reader.Id, Op = op, NowNs = reader.U64(root, "nowNs") };
    }

    private static TearRequest Reply(Reader reader, JsonElement root, string[] head)
    {
        reader.Keys(root, [.. head, "node", "nowNs", "calls"]);
        ReadCalls(reader, root);
        return new TearRequest
        {
            Id = reader.Id,
            Op = "reply",
            Node = reader.NonEmpty(root, "node"),
            NowNs = reader.U64(root, "nowNs"),
        };
    }

    private static TearRequest NodeClock(Reader reader, JsonElement root, string[] head, string op)
    {
        reader.Keys(root, [.. head, "node", "nowNs"]);
        return new TearRequest
        {
            Id = reader.Id,
            Op = op,
            Node = reader.NonEmpty(root, "node"),
            NowNs = reader.U64(root, "nowNs"),
        };
    }

    private static TearRequest Turn(Reader reader, JsonElement root, string[] head)
    {
        reader.Keys(root, [.. head, "node", "nowNs", "deliver", "timers", "schedules"]);
        var node = reader.NonEmpty(root, "node");
        var nowNs = reader.U64(root, "nowNs");
        _ = ReadSchedules(reader, root);
        var hasDeliver = root.TryGetProperty("deliver", out var deliver);
        var hasTimers = root.TryGetProperty("timers", out var timers);
        if (hasDeliver == hasTimers)
        {
            reader.Fail("a turn has exactly one of 'deliver' or 'timers'");
        }

        if (hasTimers && (timers.ValueKind != JsonValueKind.True))
        {
            reader.Fail("'timers' must be true");
        }

        if (hasDeliver && deliver.ValueKind != JsonValueKind.Object)
        {
            reader.Fail("'deliver' must be an object");
        }

        return new TearRequest { Id = reader.Id, Op = "turn", Node = node, NowNs = nowNs, HasDeliver = hasDeliver };
    }

    private static long? ReadSchedules(Reader reader, JsonElement root)
    {
        var schedules = reader.Obj(reader.Has(root, "schedules"), "schedules");
        reader.Keys(schedules, ["platform", "runtime", "db"]);
        long? calls = null;
        foreach (var stream in new[] { "platform", "runtime", "db" })
        {
            if (!schedules.TryGetProperty(stream, out var schedule))
            {
                continue;
            }

            var value = ReadSchedule(reader, schedule, "schedules." + stream);
            if (string.Equals(stream, "runtime", StringComparison.Ordinal))
            {
                calls = value;
            }
        }

        return calls;
    }

    private static long? ReadSchedule(Reader reader, JsonElement value, string field)
    {
        var schedule = reader.Obj(value, field);
        if (schedule.TryGetProperty("replay", out var replay))
        {
            reader.Keys(schedule, ["replay", "calls"]);
            if (replay.ValueKind != JsonValueKind.Array)
            {
                reader.Fail($"'{field}.replay' must be an array");
            }

            foreach (var entry in replay.EnumerateArray())
            {
                var decision = reader.Obj(entry, field + ".replay");
                reader.Keys(decision, ["at", "pick", "among", "nth"]);
                _ = reader.Int(decision, "at", 0);
                _ = reader.Int(decision, "pick", 0);
                if (decision.TryGetProperty("among", out _))
                {
                    _ = reader.Strings(decision, "among");
                }

                _ = reader.OptionalCount(decision, "nth");
            }

            return reader.OptionalCount(schedule, "calls");
        }

        reader.Keys(schedule, ["strategy", "seed", "depth", "points", "calls"]);
        var strategy = reader.Str(schedule, "strategy");
        if (strategy is not ("random" or "pct"))
        {
            reader.Fail($"'{field}.strategy' must be \"random\" or \"pct\"");
        }

        _ = reader.U64(schedule, "seed");
        _ = reader.OptionalCount(schedule, "depth");
        _ = reader.OptionalCount(schedule, "points");
        return reader.OptionalCount(schedule, "calls");
    }

    private static void ReadCalls(Reader reader, JsonElement root)
    {
        var calls = reader.Array(root, "calls");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var call in calls.EnumerateArray())
        {
            var obj = reader.Obj(call, "calls");
            reader.Keys(obj, ["id", "service", "method", "path", "headers", "body", "started"]);
            var id = reader.NonEmpty(obj, "id");
            if (!seen.Add(id))
            {
                reader.Fail("'calls' has open call id '" + id + "' twice");
            }

            _ = reader.NonEmpty(obj, "service");
            _ = reader.NonEmpty(obj, "method");
            _ = reader.NonEmpty(obj, "path");
            var headers = reader.Obj(reader.Has(obj, "headers"), "headers");
            foreach (var header in headers.EnumerateObject())
            {
                if (header.Name.Length == 0)
                {
                    reader.Fail("an open call's header name must not be empty");
                }

                if (header.Value.ValueKind != JsonValueKind.String
                    && (header.Value.ValueKind != JsonValueKind.Array || header.Value.GetArrayLength() < 2
                        || header.Value.EnumerateArray().Any(static item => item.ValueKind != JsonValueKind.String)))
                {
                    reader.Fail($"'headers.{header.Name}' must be a string or an array of two or more strings");
                }
            }

            _ = reader.Has(obj, "body");
            _ = reader.Bool(obj, "started");
        }
    }

    private static long ReadId(JsonElement root)
    {
        if (!root.TryGetProperty("id", out var id)
            || id.ValueKind != JsonValueKind.Number
            || !id.TryGetInt64(out var value)
            || value < 0
            || value > MaxSafeInteger)
        {
            throw new ProtocolErrorException("missing or invalid id", null);
        }

        return value;
    }

    private sealed class Reader(long id)
    {
        public long Id { get; } = id;

        [DoesNotReturn]
        public void Fail(string message) => throw new ProtocolErrorException(message, Id);

        public JsonElement Obj(JsonElement value, string field)
        {
            if (value.ValueKind != JsonValueKind.Object)
            {
                Fail("'" + field + "' must be an object");
            }

            return value;
        }

        public JsonElement Has(JsonElement obj, string field)
        {
            if (!obj.TryGetProperty(field, out var value))
            {
                Fail("missing field '" + field + "'");
            }

            return value;
        }

        public void Keys(JsonElement obj, IReadOnlyCollection<string> allowed)
        {
            var allowedSet = new HashSet<string>(allowed, StringComparer.Ordinal);
            foreach (var prop in obj.EnumerateObject())
            {
                if (!allowedSet.Contains(prop.Name))
                {
                    Fail("unknown field '" + prop.Name + "'");
                }
            }
        }

        public string Str(JsonElement obj, string field)
        {
            var value = Has(obj, field);
            if (value.ValueKind != JsonValueKind.String)
            {
                Fail("'" + field + "' must be a string");
            }

            return value.GetString() ?? string.Empty;
        }

        public string NonEmpty(JsonElement obj, string field)
        {
            var value = Str(obj, field);
            if (value.Length == 0)
            {
                Fail("'" + field + "' must not be empty");
            }

            return value;
        }

        public string? StrOrNull(JsonElement obj, string field)
        {
            var value = Has(obj, field);
            if (value.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            if (value.ValueKind != JsonValueKind.String)
            {
                Fail("'" + field + "' must be a string or null");
            }

            return value.GetString();
        }

        public bool Bool(JsonElement obj, string field)
        {
            var value = Has(obj, field);
            if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                Fail("'" + field + "' must be a boolean");
            }

            return value.GetBoolean();
        }

        public long? OptionalCount(JsonElement obj, string field) =>
            obj.TryGetProperty(field, out _) ? Int(obj, field, 1) : null;

        public long Int(JsonElement obj, string field, long min)
        {
            var value = Has(obj, field);
            long number = 0;
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out number)
                || number < min || number > MaxSafeInteger)
            {
                Fail($"'{field}' must be an integer in {min}..{MaxSafeInteger}");
            }

            return number;
        }

        public ulong U64(JsonElement obj, string field)
        {
            var value = Has(obj, field);
            if (value.ValueKind != JsonValueKind.String)
            {
                Fail("'" + field + "' must be a decimal u64 string");
            }

            var text = value.GetString() ?? string.Empty;
            if (!IsDecimalU64String(text))
            {
                Fail("'" + field + "' must be a decimal u64 string");
            }

            if (!ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            {
                Fail("'" + field + "' must be a decimal u64 string");
            }

            return number;
        }

        public string[] Strings(JsonElement obj, string field)
        {
            var value = Has(obj, field);
            if (value.ValueKind != JsonValueKind.Array)
            {
                Fail("'" + field + "' must be an array of strings");
            }

            var result = new List<string>();
            foreach (var item in value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    Fail("'" + field + "' must be an array of strings");
                }

                result.Add(item.GetString() ?? string.Empty);
            }

            return [.. result];
        }

        public Dictionary<string, string> StringMap(JsonElement obj, string field)
        {
            var value = Obj(Has(obj, field), field);
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var prop in value.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.String)
                {
                    Fail("'" + field + "." + prop.Name + "' must be a string");
                }

                result[prop.Name] = prop.Value.GetString() ?? string.Empty;
            }

            return result;
        }

        public JsonElement Array(JsonElement obj, string field)
        {
            var value = Has(obj, field);
            if (value.ValueKind != JsonValueKind.Array)
            {
                Fail("'" + field + "' must be an array");
            }

            return value;
        }
    }
}
