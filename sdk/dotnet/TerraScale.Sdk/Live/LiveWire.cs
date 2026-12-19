using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TerraScale.Sdk;

internal sealed record LiveWireRow(StoredDocument Document, string Hash);

internal sealed record LiveRowChange(string Id, string Hash, IReadOnlyList<LiveFieldPatch> Patches);

internal sealed record LiveRowMove(string Id, string? AfterId);

internal sealed record LiveQueryFrame(
    string? Digest,
    bool Reset,
    bool HasTotal,
    long? Total,
    IReadOnlyList<string> Removed,
    IReadOnlyList<LiveRowChange> Changed,
    IReadOnlyList<LiveWireRow> Put,
    IReadOnlyList<LiveRowMove> Moved,
    IReadOnlyList<IReadOnlyDictionary<string, JsonElement>>? Aggregate);

internal sealed record LiveFrame(
    LiveWatermark? Watermark,
    IReadOnlyDictionary<string, LiveWatermark>? Cuts,
    string? StreamId,
    IReadOnlyList<KeyValuePair<string, LiveQueryFrame>> Queries)
{
    public LiveWatermark? PositionOf(string name) =>
        Cuts is not null && Cuts.TryGetValue(name, out var cut) ? cut : Watermark;
}

internal sealed record LiveServerError(string? Query, string Code, string Message, bool Retryable);

internal readonly record struct LiveWireInvalid(string Message);

internal readonly union LiveFrameParse(LiveFrame, LiveWireInvalid);

internal readonly union LiveErrorParse(LiveServerError, LiveWireInvalid);

internal sealed record LiveResume(string? Digest, IReadOnlyList<KeyValuePair<string, string>> Rows);

internal sealed record LiveRequestEntry(string Name, JsonObject Spec, LiveResume? Resume);

internal static class LiveWire
{
    public const string LiveEvent = "live";

    public const string ErrorEvent = "error";

    public const string RevokedEvent = "revoked";

    public const string ClosedEvent = "closed";

    public const string ShutdownEvent = "shutdown";

    public const string StreamHeader = "X-TerraScale-Live-Stream";

    public const int DigestBytes = 8;

    private const byte DigestTag = (byte)'q';

    private const byte AbsentTag = 0;

    private const byte PresentTag = 1;

    private static readonly IReadOnlyDictionary<string, long> EmptyVector =
        new Dictionary<string, long>(StringComparer.Ordinal);

    public static readonly JsonElement NullElement = JsonElement.Parse("null");

    private static readonly JsonElement TrueElement = JsonElement.Parse("true");

    private static readonly JsonElement FalseElement = JsonElement.Parse("false");

    internal delegate IReadOnlyList<IReadOnlyDictionary<string, JsonElement>>? AggregateReuser(string queryName, ReadOnlySpan<byte> rawAggregate);

    public static LiveFrameParse ParseFrame(ReadOnlyMemory<byte> data) => ParseFrame(data, null);

    internal static LiveFrameParse ParseFrame(ReadOnlyMemory<byte> data, AggregateReuser? reuseAggregate)
    {
        if (ParseDocument(data) is not { } document)
        {
            return new LiveWireInvalid("The live event data is not valid JSON.");
        }
        using (document)
        {
            var reader = new FrameReader(reuseAggregate);
            var frame = reader.Frame(document.RootElement);
            if (reader.Error is { } error || frame is null)
            {
                return new LiveWireInvalid(reader.Error ?? "The live event could not be read.");
            }
            return frame;
        }
    }

    public static LiveErrorParse ParseError(ReadOnlyMemory<byte> data)
    {
        if (ParseDocument(data) is not { } document)
        {
            return new LiveWireInvalid("The error event data is not valid JSON.");
        }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new LiveWireInvalid("The error event data must be a JSON object.");
            }
            return new LiveServerError(
                TextOf(root, "q"),
                TextOf(root, "code") ?? ApiErrorCodes.ServerError,
                TextOf(root, "message") ?? "The live query failed.",
                root.TryGetProperty("retryable", out var retryable) && retryable.ValueKind == JsonValueKind.True);
        }
    }

    public static string Reason(ReadOnlyMemory<byte> data, string fallback)
    {
        if (ParseDocument(data) is not { } document)
        {
            return fallback;
        }
        using (document)
        {
            return document.RootElement.ValueKind == JsonValueKind.Object && TextOf(document.RootElement, "reason") is { Length: > 0 } reason
                ? reason
                : fallback;
        }
    }

    public static HttpContent BuildRequest(IReadOnlyList<LiveRequestEntry> entries, int maxEventBytes) =>
        SdkTransport.WriteJson(writer => WriteRequest(writer, entries, maxEventBytes));

    private static void WriteRequest(Utf8JsonWriter writer, IReadOnlyList<LiveRequestEntry> entries, int maxEventBytes)
    {
        writer.WriteStartObject();
        writer.WriteStartObject("queries");
        foreach (var entry in entries)
        {
            writer.WritePropertyName(entry.Name);
            entry.Spec.WriteTo(writer);
        }
        writer.WriteEndObject();
        writer.WriteStartObject("resume");
        foreach (var entry in entries)
        {
            if (entry.Resume is not { } resume)
            {
                continue;
            }
            writer.WriteStartObject(entry.Name);
            if (resume.Digest is { } digest)
            {
                writer.WriteString("d", digest);
            }
            writer.WriteStartObject("rows");
            foreach (var (id, hash) in resume.Rows)
            {
                writer.WriteString(id, hash);
            }
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
        writer.WriteNumber("maxEventBytes", maxEventBytes);
        writer.WriteEndObject();
    }

    public static string Digest(long? total, IReadOnlyList<KeyValuePair<string, string>> rows)
    {
        var buffer = SdkBuffers.Rent();
        try
        {
            AppendDigestHeader(buffer, total, rows.Count);
            for (var i = 0; i < rows.Count; i++)
            {
                AppendText(buffer, rows[i].Key);
                AppendText(buffer, rows[i].Value);
            }
            return EndDigest(buffer.WrittenSpan);
        }
        finally
        {
            SdkBuffers.Return(buffer);
        }
    }

    public static string Digest(long? total, IReadOnlyList<LiveSlot> rows)
    {
        var buffer = SdkBuffers.Rent();
        try
        {
            AppendDigestHeader(buffer, total, rows.Count);
            for (var i = 0; i < rows.Count; i++)
            {
                var slot = rows[i];
                AppendText(buffer, slot.Id);
                AppendText(buffer, slot.Hash);
            }
            return EndDigest(buffer.WrittenSpan);
        }
        finally
        {
            SdkBuffers.Return(buffer);
        }
    }

    private static void AppendDigestHeader(ArrayBufferWriter<byte> buffer, long? total, int rows)
    {
        if (total is { } count)
        {
            var span = buffer.GetSpan(2 + sizeof(long) * 2);
            span[0] = DigestTag;
            span[1] = PresentTag;
            BinaryPrimitives.WriteInt64LittleEndian(span.Slice(2, sizeof(long)), count);
            BinaryPrimitives.WriteInt64LittleEndian(span.Slice(2 + sizeof(long), sizeof(long)), rows);
            buffer.Advance(2 + sizeof(long) * 2);
        }
        else
        {
            var span = buffer.GetSpan(2 + sizeof(long));
            span[0] = DigestTag;
            span[1] = AbsentTag;
            BinaryPrimitives.WriteInt64LittleEndian(span.Slice(2, sizeof(long)), rows);
            buffer.Advance(2 + sizeof(long));
        }
    }

    private static string EndDigest(ReadOnlySpan<byte> payload)
    {
        Span<byte> sha = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(payload, sha);
        return Base64Url.EncodeToString(sha[..DigestBytes]);
    }

    private static void AppendText(ArrayBufferWriter<byte> buffer, string value)
    {
        var max = Encoding.UTF8.GetMaxByteCount(value.Length);
        var span = buffer.GetSpan(1 + sizeof(long) + max);
        span[0] = PresentTag;
        var written = Encoding.UTF8.GetBytes(value, span[(1 + sizeof(long))..]);
        BinaryPrimitives.WriteInt64LittleEndian(span.Slice(1, sizeof(long)), written);
        buffer.Advance(1 + sizeof(long) + written);
    }

    private static JsonDocument? ParseDocument(ReadOnlyMemory<byte> data)
    {
        try
        {
            return JsonDocument.Parse(data);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonElement Owned(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => NullElement,
        JsonValueKind.True => TrueElement,
        JsonValueKind.False => FalseElement,
        _ => value.Clone(),
    };

    private static string? TextOf(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private struct FrameReader(AggregateReuser? reuseAggregate)
    {
        public string? Error { get; private set; }

        public LiveFrame? Frame(JsonElement root)
        {
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Fail<LiveFrame>("A live frame must be a JSON object.");
            }
            LiveWatermark? watermark = null;
            if (root.TryGetProperty("w", out var w) && w.ValueKind != JsonValueKind.Null)
            {
                watermark = Watermark(w);
                if (watermark is null)
                {
                    return null;
                }
            }
            var cuts = watermark is not null && root.TryGetProperty("c", out var c) ? Cuts(c, watermark) : null;
            var streamId = TextOf(root, "sid") is { Length: > 0 } sid ? sid : null;
            List<KeyValuePair<string, LiveQueryFrame>>? queries = null;
            if (root.TryGetProperty("q", out var q) && q.ValueKind != JsonValueKind.Null)
            {
                if (q.ValueKind != JsonValueKind.Object)
                {
                    return Fail<LiveFrame>("The live frame 'q' member must be an object.");
                }
                foreach (var property in q.EnumerateObject())
                {
                    var queryName = property.Name;
                    if (Query(queryName, property.Value) is not { } frame)
                    {
                        return null;
                    }
                    (queries ??= []).Add(new(queryName, frame));
                }
            }
            return new LiveFrame(watermark, cuts, streamId, queries is null ? Array.Empty<KeyValuePair<string, LiveQueryFrame>>() : queries);
        }

        private static Dictionary<string, LiveWatermark>? Cuts(JsonElement c, LiveWatermark watermark)
        {
            if (c.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            Dictionary<string, LiveWatermark>? cuts = null;
            foreach (var property in c.EnumerateObject())
            {
                if (Cut(property.Value, watermark) is { } cut)
                {
                    (cuts ??= new Dictionary<string, LiveWatermark>(StringComparer.Ordinal))[property.Name] = cut;
                }
            }
            return cuts;
        }

        private static LiveWatermark? Cut(JsonElement cut, LiveWatermark watermark)
        {
            if (cut.ValueKind != JsonValueKind.Object
                || !cut.TryGetProperty("s", out var s)
                || s.ValueKind != JsonValueKind.Number
                || !s.TryGetInt64(out var seq))
            {
                return null;
            }
            var epoch = watermark.Epoch;
            if (cut.TryGetProperty("e", out var e) && e.ValueKind != JsonValueKind.Null && (e.ValueKind != JsonValueKind.Number || !e.TryGetInt64(out epoch)))
            {
                return null;
            }
            var vector = new Dictionary<string, long>(watermark.Vector, StringComparer.Ordinal);
            if (cut.TryGetProperty("vv", out var vv) && vv.ValueKind != JsonValueKind.Null)
            {
                if (vv.ValueKind != JsonValueKind.Object)
                {
                    return null;
                }
                foreach (var entry in vv.EnumerateObject())
                {
                    if (entry.Value.ValueKind != JsonValueKind.Number || !entry.Value.TryGetInt64(out var reached))
                    {
                        return null;
                    }
                    if (reached == 0)
                    {
                        vector.Remove(entry.Name);
                    }
                    else
                    {
                        vector[entry.Name] = reached;
                    }
                }
            }
            if (watermark.Node.Length > 0)
            {
                vector[watermark.Node] = seq;
            }
            return new LiveWatermark(epoch, watermark.Node, seq, vector);
        }

        private LiveWatermark? Watermark(JsonElement w)
        {
            if (w.ValueKind != JsonValueKind.Object)
            {
                return Fail<LiveWatermark>("The live watermark must be an object.");
            }
            Dictionary<string, long>? vector = null;
            if (w.TryGetProperty("vv", out var vv) && vv.ValueKind != JsonValueKind.Null)
            {
                if (vv.ValueKind != JsonValueKind.Object)
                {
                    return Fail<LiveWatermark>("The live version vector must be an object.");
                }
                foreach (var entry in vv.EnumerateObject())
                {
                    if (entry.Value.ValueKind != JsonValueKind.Number || !entry.Value.TryGetInt64(out var seq))
                    {
                        return Fail<LiveWatermark>($"The version vector entry '{entry.Name}' must be an integer.");
                    }
                    (vector ??= new Dictionary<string, long>(StringComparer.Ordinal))[entry.Name] = seq;
                }
            }
            var epoch = Int64(w, "e");
            var seqValue = Int64(w, "s");
            return epoch is { } e && seqValue is { } s
                ? new LiveWatermark(e, TextOf(w, "n") ?? string.Empty, s, vector is null ? EmptyVector : vector)
                : null;
        }

        private LiveQueryFrame? Query(string queryName, JsonElement q)
        {
            if (q.ValueKind != JsonValueKind.Object)
            {
                return Fail<LiveQueryFrame>("Each live query frame must be an object.");
            }
            var hasTotal = q.TryGetProperty("total", out var totalElement);
            long? total = null;
            if (hasTotal && totalElement.ValueKind != JsonValueKind.Null)
            {
                if (totalElement.ValueKind != JsonValueKind.Number || !totalElement.TryGetInt64(out var count))
                {
                    return Fail<LiveQueryFrame>("The live query 'total' must be an integer.");
                }
                total = count;
            }
            var removed = ReadRemoved(q);
            var changed = ReadChanged(q);
            var put = ReadPut(q);
            var moved = ReadMoved(q);
            var aggregate = q.TryGetProperty("agg", out var agg) && agg.ValueKind != JsonValueKind.Null ? Aggregate(queryName, agg) : null;
            if (Error is not null || removed is null || changed is null || put is null || moved is null)
            {
                return null;
            }
            return new LiveQueryFrame(
                TextOf(q, "d"),
                q.TryGetProperty("reset", out var reset) && reset.ValueKind == JsonValueKind.True,
                hasTotal,
                total,
                removed,
                changed,
                put,
                moved,
                aggregate);
        }

        private IReadOnlyList<string>? ReadRemoved(JsonElement owner)
        {
            if (!owner.TryGetProperty("rm", out var array) || array.ValueKind == JsonValueKind.Null)
            {
                return Array.Empty<string>();
            }
            if (array.ValueKind != JsonValueKind.Array)
            {
                return Fail<IReadOnlyList<string>>("The live query 'rm' member must be an array.");
            }
            var length = array.GetArrayLength();
            if (length == 0)
            {
                return Array.Empty<string>();
            }
            var items = new List<string>(length);
            foreach (var element in array.EnumerateArray())
            {
                if (RemovedId(element) is not { } item)
                {
                    return Error is null ? Fail<IReadOnlyList<string>>("The live query 'rm' member contains an invalid entry.") : null;
                }
                items.Add(item);
            }
            return items;
        }

        private IReadOnlyList<LiveRowChange>? ReadChanged(JsonElement owner)
        {
            if (!owner.TryGetProperty("chg", out var array) || array.ValueKind == JsonValueKind.Null)
            {
                return Array.Empty<LiveRowChange>();
            }
            if (array.ValueKind != JsonValueKind.Array)
            {
                return Fail<IReadOnlyList<LiveRowChange>>("The live query 'chg' member must be an array.");
            }
            var length = array.GetArrayLength();
            if (length == 0)
            {
                return Array.Empty<LiveRowChange>();
            }
            var items = new List<LiveRowChange>(length);
            foreach (var element in array.EnumerateArray())
            {
                if (Change(element) is not { } item)
                {
                    return Error is null ? Fail<IReadOnlyList<LiveRowChange>>("The live query 'chg' member contains an invalid entry.") : null;
                }
                items.Add(item);
            }
            return items;
        }

        private IReadOnlyList<LiveWireRow>? ReadPut(JsonElement owner)
        {
            if (!owner.TryGetProperty("put", out var array) || array.ValueKind == JsonValueKind.Null)
            {
                return Array.Empty<LiveWireRow>();
            }
            if (array.ValueKind != JsonValueKind.Array)
            {
                return Fail<IReadOnlyList<LiveWireRow>>("The live query 'put' member must be an array.");
            }
            var length = array.GetArrayLength();
            if (length == 0)
            {
                return Array.Empty<LiveWireRow>();
            }
            var items = new List<LiveWireRow>(length);
            foreach (var element in array.EnumerateArray())
            {
                if (Row(element) is not { } item)
                {
                    return Error is null ? Fail<IReadOnlyList<LiveWireRow>>("The live query 'put' member contains an invalid entry.") : null;
                }
                items.Add(item);
            }
            return items;
        }

        private IReadOnlyList<LiveRowMove>? ReadMoved(JsonElement owner)
        {
            if (!owner.TryGetProperty("mv", out var array) || array.ValueKind == JsonValueKind.Null)
            {
                return Array.Empty<LiveRowMove>();
            }
            if (array.ValueKind != JsonValueKind.Array)
            {
                return Fail<IReadOnlyList<LiveRowMove>>("The live query 'mv' member must be an array.");
            }
            var length = array.GetArrayLength();
            if (length == 0)
            {
                return Array.Empty<LiveRowMove>();
            }
            var items = new List<LiveRowMove>(length);
            foreach (var element in array.EnumerateArray())
            {
                if (Move(element) is not { } item)
                {
                    return Error is null ? Fail<IReadOnlyList<LiveRowMove>>("The live query 'mv' member contains an invalid entry.") : null;
                }
                items.Add(item);
            }
            return items;
        }

        private string? RemovedId(JsonElement element) =>
            element.ValueKind == JsonValueKind.String && element.GetString() is { Length: > 0 } id ? id : Fail<string>("Removed row ids must be strings.");

        private LiveWireRow? Row(JsonElement row)
        {
            if (row.ValueKind != JsonValueKind.Object || TextOf(row, "id") is not { Length: > 0 } id || TextOf(row, "h") is not { } hash)
            {
                return Fail<LiveWireRow>("Each put row must be an object with string 'id' and 'h' members.");
            }
            var data = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            if (row.TryGetProperty("data", out var payload) && payload.ValueKind != JsonValueKind.Null)
            {
                if (payload.ValueKind != JsonValueKind.Object)
                {
                    return Fail<LiveWireRow>($"The data of row '{id}' must be an object.");
                }
                foreach (var property in payload.Clone().EnumerateObject())
                {
                    data[property.Name] = property.Value;
                }
            }
            return new LiveWireRow(new StoredDocument(id, Date(row, "createdAt"), Date(row, "updatedAt"), data), hash);
        }

        private LiveRowChange? Change(JsonElement change)
        {
            if (change.ValueKind != JsonValueKind.Array
                || change.GetArrayLength() < 2
                || change[0].ValueKind != JsonValueKind.String
                || change[1].ValueKind != JsonValueKind.String
                || change[0].GetString() is not { Length: > 0 } id)
            {
                return Fail<LiveRowChange>("Each changed row must be an array of [id, hash, patches].");
            }
            var patches = new List<LiveFieldPatch>();
            if (change.GetArrayLength() > 2 && change[2].ValueKind != JsonValueKind.Null)
            {
                if (change[2].ValueKind != JsonValueKind.Array)
                {
                    return Fail<LiveRowChange>($"The patches of row '{id}' must be an array.");
                }
                foreach (var patch in change[2].EnumerateArray())
                {
                    if (Patch(patch) is not { } parsed)
                    {
                        return null;
                    }
                    patches.Add(parsed);
                }
            }
            return new LiveRowChange(id, change[1].GetString() ?? string.Empty, patches);
        }

        private LiveFieldPatch? Patch(JsonElement patch)
        {
            if (patch.ValueKind != JsonValueKind.Array || patch.GetArrayLength() < 2 || patch[0].ValueKind != JsonValueKind.String)
            {
                Error ??= "Each field patch must be an array of [op, path, value?].";
                return null;
            }
            if (Path(patch[1]) is not { } path)
            {
                return null;
            }
            var op = patch[0].GetString();
            if (string.Equals(op, "=", StringComparison.Ordinal))
            {
                return new LiveFieldSet(path, patch.GetArrayLength() > 2 ? Owned(patch[2]) : NullElement);
            }
            if (string.Equals(op, "-", StringComparison.Ordinal))
            {
                return new LiveFieldRemoved(path);
            }
            Error ??= $"Unknown field patch operation '{op}'.";
            return null;
        }

        private List<string>? Path(JsonElement path)
        {
            if (path.ValueKind != JsonValueKind.Array || path.GetArrayLength() == 0)
            {
                return Fail<List<string>>("Field patch paths must be non-empty arrays.");
            }
            var segments = new List<string>(path.GetArrayLength());
            foreach (var segment in path.EnumerateArray())
            {
                if (segment.ValueKind == JsonValueKind.String && segment.GetString() is { } name)
                {
                    segments.Add(name);
                }
                else if (segment.ValueKind == JsonValueKind.Number && segment.TryGetInt32(out var index) && index >= 0)
                {
                    segments.Add(index.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
                else
                {
                    return Fail<List<string>>("Field patch path segments must be strings or non-negative integers.");
                }
            }
            return segments;
        }

        private LiveRowMove? Move(JsonElement move)
        {
            if (move.ValueKind != JsonValueKind.Array
                || move.GetArrayLength() < 1
                || move[0].ValueKind != JsonValueKind.String
                || move[0].GetString() is not { Length: > 0 } id)
            {
                return Fail<LiveRowMove>("Each move must be an array of [id, afterId].");
            }
            if (move.GetArrayLength() < 2 || move[1].ValueKind == JsonValueKind.Null)
            {
                return new LiveRowMove(id, null);
            }
            return move[1].ValueKind == JsonValueKind.String && move[1].GetString() is { Length: > 0 } after
                ? new LiveRowMove(id, after)
                : Fail<LiveRowMove>($"The move target of row '{id}' must be a string or null.");
        }

        private IReadOnlyList<IReadOnlyDictionary<string, JsonElement>>? Aggregate(string queryName, JsonElement agg)
        {
            if (agg.ValueKind != JsonValueKind.Array)
            {
                return Fail<IReadOnlyList<IReadOnlyDictionary<string, JsonElement>>>("The live query 'agg' member must be an array.");
            }
            if (reuseAggregate is not null && reuseAggregate(queryName, JsonMarshal.GetRawUtf8Value(agg)) is { } reused)
            {
                return reused;
            }
            var count = agg.GetArrayLength();
            if (count == 0)
            {
                return Array.Empty<IReadOnlyDictionary<string, JsonElement>>();
            }
            var namesValid = LiveAggregateRow.NamesValid(agg);
            foreach (var row in agg.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object)
                {
                    return Fail<IReadOnlyList<IReadOnlyDictionary<string, JsonElement>>>("Each aggregate row must be an object.");
                }
                if (!namesValid)
                {
                    LiveAggregateRow.ValidateNames(row);
                }
            }
            return new LiveAggregateRows(agg.Clone(), count);
        }

        private long? Int64(JsonElement owner, string name)
        {
            if (!owner.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
            {
                return 0;
            }
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number))
            {
                return number;
            }
            Error ??= $"The watermark member '{name}' must be an integer.";
            return null;
        }

        private static DateTimeOffset Date(JsonElement owner, string name) =>
            owner.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out var date)
                ? date
                : DateTimeOffset.MinValue;

        private T? Fail<T>(string message)
            where T : class
        {
            Error ??= message;
            return null;
        }
    }
}

internal static class LiveJson
{
    private const int InitialBytes = 512;

    private const int MaxRetainedBytes = 64 * 1024;

    [ThreadStatic]
    private static ArrayBufferWriter<byte>? _cachedBuffer;

    [ThreadStatic]
    private static Utf8JsonWriter? _cachedWriter;

    public static JsonElement Write<TState>(TState state, Action<Utf8JsonWriter, TState> write)
    {
        var buffer = _cachedBuffer ?? new ArrayBufferWriter<byte>(InitialBytes);
        var writer = _cachedWriter;
        _cachedBuffer = null;
        _cachedWriter = null;
        if (writer is null)
        {
            writer = new Utf8JsonWriter(buffer);
        }
        else
        {
            writer.Reset(buffer);
        }
        try
        {
            write(writer, state);
            writer.Flush();
            return JsonElement.Parse(buffer.WrittenSpan);
        }
        finally
        {
            if (buffer.Capacity <= MaxRetainedBytes)
            {
                buffer.ResetWrittenCount();
                writer.Reset(buffer);
                _cachedBuffer = buffer;
                _cachedWriter = writer;
            }
        }
    }
}
