using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TerraScale;

internal sealed record LiveWireRow(LiveRawDocument Raw, string Hash)
{
    public StoredDocument Document => Raw.ToStoredDocument();
}

internal sealed record LiveRowChange(string Id, string Hash, IReadOnlyList<LiveFieldPatch> Patches, LiveRawPatch[]? RawPatches = null);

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
    IReadOnlyList<IReadOnlyDictionary<string, JsonElement>>? Aggregate,
    ReadOnlyMemory<byte> FrameData = default);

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

internal static partial class LiveWire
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

    internal static readonly JsonElement TrueElement = JsonElement.Parse("true");

    internal static readonly JsonElement FalseElement = JsonElement.Parse("false");

    internal delegate IReadOnlyList<IReadOnlyDictionary<string, JsonElement>>? AggregateReuser(string queryName, ReadOnlySpan<byte> rawAggregate);

    internal static LiveFrameParse ParseFrame(ReadOnlyMemory<byte> data, AggregateReuser? reuseAggregate, bool materializePatches = true)
    {
        try
        {
            var reader = new Utf8FrameReader(data, reuseAggregate, materializePatches);
            var frame = reader.ReadFrame();
            if (reader.Error is { } error || frame is null)
            {
                return new LiveWireInvalid(reader.Error ?? "The live event could not be read.");
            }
            return frame;
        }
        catch (JsonException)
        {
            return new LiveWireInvalid("The live event data is not valid JSON.");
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

    private static string? TextOf(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    [ThreadStatic]
    private static byte[]? t_lastNodeBytes;

    [ThreadStatic]
    private static string? t_lastNodeString;

    [ThreadStatic]
    private static byte[]? t_lastQueryBytes;

    [ThreadStatic]
    private static string? t_lastQueryString;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private static string ReadCachedString(ref Utf8JsonReader reader, ref byte[]? cachedBytes, ref string? cachedString)
    {
        if (!reader.ValueIsEscaped)
        {
            var span = reader.ValueSpan;
            if (cachedBytes is { } bytes && span.SequenceEqual(bytes))
            {
                return cachedString!;
            }
            var str = reader.GetString() ?? string.Empty;
            if (span.Length <= 128)
            {
                cachedBytes = span.ToArray();
                cachedString = str;
            }
            return str;
        }
        return reader.GetString() ?? string.Empty;
    }

    private ref partial struct Utf8FrameReader
    {
        private readonly ReadOnlyMemory<byte> _data;
        private readonly ReadOnlySpan<byte> _span;
        private readonly AggregateReuser? _reuseAggregate;
        private readonly bool _materializePatches;
        private bool _finishedFrame;
        private Utf8JsonReader _reader;

        public string? Error { get; private set; }

        public Utf8FrameReader(ReadOnlyMemory<byte> data, AggregateReuser? reuseAggregate, bool materializePatches)
        {
            _data = data;
            _span = data.Span;
            _reuseAggregate = reuseAggregate;
            _materializePatches = materializePatches;
            _reader = new Utf8JsonReader(_span);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public LiveFrame? ReadFrame()
        {
            if (!_reader.Read() || _reader.TokenType != JsonTokenType.StartObject)
            {
                return Fail<LiveFrame>("A live frame must be a JSON object.");
            }
            LiveWatermark? watermark = null;
            Dictionary<string, LiveWatermark>? cuts = null;
            ReadOnlyMemory<byte> cutsRaw = default;
            var hasCuts = false;
            string? streamId = null;
            IReadOnlyList<KeyValuePair<string, LiveQueryFrame>>? queries = null;
            while (_reader.Read() && _reader.TokenType != JsonTokenType.EndObject)
            {
                if (_reader.TokenType != JsonTokenType.PropertyName)
                {
                    return Fail<LiveFrame>("A live frame must be a JSON object.");
                }
                var name = _reader.ValueSpan;
                if (!_reader.Read())
                {
                    return Fail<LiveFrame>("The live event data is not valid JSON.");
                }
                if (name.Length == 1)
                {
                    switch (name[0])
                    {
                        case (byte)'w':
                            if (_reader.TokenType != JsonTokenType.Null)
                            {
                                watermark = ReadWatermark();
                                if (watermark is null)
                                {
                                    return null;
                                }
                            }
                            continue;
                        case (byte)'c':
                            if (_reader.TokenType == JsonTokenType.StartObject)
                            {
                                var cs = checked((int)_reader.TokenStartIndex);
                                _reader.Skip();
                                var ce = checked((int)_reader.BytesConsumed);
                                cutsRaw = _data.Slice(cs, ce - cs);
                                hasCuts = true;
                            }
                            else
                            {
                                _reader.Skip();
                            }
                            continue;
                        case (byte)'q':
                            if (_reader.TokenType != JsonTokenType.Null)
                            {
                                queries = ReadQueries();
                                if (queries is null)
                                {
                                    return null;
                                }
                                if (_finishedFrame)
                                {
                                    break;
                                }
                            }
                            continue;
                    }
                }
                else if (name.SequenceEqual("sid"u8))
                {
                    if (_reader.TokenType == JsonTokenType.String && _reader.GetString() is { Length: > 0 } sid)
                    {
                        streamId = sid;
                    }
                    else
                    {
                        _reader.Skip();
                    }
                    continue;
                }
                _reader.Skip();
            }
            if (!_finishedFrame && _reader.Read())
            {
                return Fail<LiveFrame>("The live event data is not valid JSON.");
            }
            if (hasCuts && watermark is not null)
            {
                cuts = ReadCuts(cutsRaw.Span, watermark);
            }
            return new LiveFrame(watermark, cuts, streamId, queries ?? Array.Empty<KeyValuePair<string, LiveQueryFrame>>());
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private LiveWatermark? ReadWatermark()
        {
            if (_reader.TokenType != JsonTokenType.StartObject)
            {
                return Fail<LiveWatermark>("The live watermark must be an object.");
            }
            long epoch = 0;
            long seq = 0;
            string node = string.Empty;
            string? singleVvNode = null;
            long singleVvSeq = 0;
            var vvCount = 0;
            Dictionary<string, long>? vector = null;
            while (_reader.Read() && _reader.TokenType != JsonTokenType.EndObject)
            {
                var prop = _reader.ValueSpan;
                if (!_reader.Read())
                {
                    return Fail<LiveWatermark>("The live event data is not valid JSON.");
                }
                if (prop.Length == 1)
                {
                    switch (prop[0])
                    {
                        case (byte)'e':
                            if (!ReadOptionalInt64("e", out epoch))
                            {
                                return null;
                            }
                            continue;
                        case (byte)'s':
                            if (!ReadOptionalInt64("s", out seq))
                            {
                                return null;
                            }
                            continue;
                        case (byte)'n':
                            if (_reader.TokenType == JsonTokenType.String)
                            {
                                node = ReadCachedString(ref _reader, ref t_lastNodeBytes, ref t_lastNodeString);
                            }
                            else
                            {
                                _reader.Skip();
                            }
                            continue;
                    }
                }
                else if (prop.SequenceEqual("vv"u8))
                {
                    if (_reader.TokenType == JsonTokenType.Null)
                    {
                        continue;
                    }
                    if (_reader.TokenType != JsonTokenType.StartObject)
                    {
                        return Fail<LiveWatermark>("The live version vector must be an object.");
                    }
                    while (_reader.Read() && _reader.TokenType != JsonTokenType.EndObject)
                    {
                        var entryName = ReadCachedString(ref _reader, ref t_lastNodeBytes, ref t_lastNodeString);
                        if (!_reader.Read() || _reader.TokenType != JsonTokenType.Number || !_reader.TryGetInt64(out var entrySeq))
                        {
                            return Fail<LiveWatermark>($"The version vector entry '{entryName}' must be an integer.");
                        }
                        if (vvCount == 0)
                        {
                            singleVvNode = entryName;
                            singleVvSeq = entrySeq;
                            vvCount = 1;
                        }
                        else
                        {
                            if (vector is null)
                            {
                                vector = new Dictionary<string, long>(StringComparer.Ordinal) { [singleVvNode!] = singleVvSeq };
                            }
                            vector[entryName] = entrySeq;
                            vvCount++;
                        }
                    }
                    continue;
                }
                _reader.Skip();
            }
            IReadOnlyDictionary<string, long> resolved = vector is not null
                ? vector
                : vvCount == 1
                    ? new LiveSingleNodeVector(singleVvNode!, singleVvSeq)
                    : EmptyVector;
            return new LiveWatermark(epoch, node, seq, resolved);
        }

        private bool ReadOptionalInt64(string name, out long value)
        {
            if (_reader.TokenType == JsonTokenType.Null)
            {
                value = 0;
                return true;
            }
            if (_reader.TokenType == JsonTokenType.Number && _reader.TryGetInt64(out value))
            {
                return true;
            }
            Error ??= $"The watermark member '{name}' must be an integer.";
            value = 0;
            return false;
        }

        private static Dictionary<string, LiveWatermark>? ReadCuts(ReadOnlySpan<byte> cutsSpan, LiveWatermark watermark)
        {
            var r = new Utf8JsonReader(cutsSpan);
            if (!r.Read() || r.TokenType != JsonTokenType.StartObject)
            {
                return null;
            }
            Dictionary<string, LiveWatermark>? cuts = null;
            while (r.Read() && r.TokenType != JsonTokenType.EndObject)
            {
                var name = r.GetString() ?? string.Empty;
                if (!r.Read())
                {
                    break;
                }
                if (ReadCut(ref r, watermark) is { } cut)
                {
                    (cuts ??= new Dictionary<string, LiveWatermark>(StringComparer.Ordinal))[name] = cut;
                }
            }
            return cuts;
        }

        private static LiveWatermark? ReadCut(ref Utf8JsonReader r, LiveWatermark watermark)
        {
            if (r.TokenType != JsonTokenType.StartObject)
            {
                r.Skip();
                return null;
            }
            var hasSeq = false;
            long seq = 0;
            var epoch = watermark.Epoch;
            Dictionary<string, long>? vector = null;
            var valid = true;
            while (r.Read() && r.TokenType != JsonTokenType.EndObject)
            {
                var prop = r.ValueSpan;
                if (!r.Read())
                {
                    return null;
                }
                if (prop.SequenceEqual("s"u8))
                {
                    if (r.TokenType != JsonTokenType.Number || !r.TryGetInt64(out seq))
                    {
                        valid = false;
                    }
                    else
                    {
                        hasSeq = true;
                    }
                }
                else if (prop.SequenceEqual("e"u8))
                {
                    if (r.TokenType != JsonTokenType.Null && (r.TokenType != JsonTokenType.Number || !r.TryGetInt64(out epoch)))
                    {
                        valid = false;
                    }
                }
                else if (prop.SequenceEqual("vv"u8))
                {
                    if (r.TokenType == JsonTokenType.Null)
                    {
                        continue;
                    }
                    if (r.TokenType != JsonTokenType.StartObject)
                    {
                        r.Skip();
                        valid = false;
                        continue;
                    }
                    vector ??= new Dictionary<string, long>(watermark.Vector, StringComparer.Ordinal);
                    while (r.Read() && r.TokenType != JsonTokenType.EndObject)
                    {
                        var key = r.GetString() ?? string.Empty;
                        if (!r.Read() || r.TokenType != JsonTokenType.Number || !r.TryGetInt64(out var reached))
                        {
                            r.Skip();
                            valid = false;
                            continue;
                        }
                        if (reached == 0)
                        {
                            vector.Remove(key);
                        }
                        else
                        {
                            vector[key] = reached;
                        }
                    }
                }
                else
                {
                    r.Skip();
                }
            }
            if (!valid || !hasSeq)
            {
                return null;
            }
            vector ??= new Dictionary<string, long>(watermark.Vector, StringComparer.Ordinal);
            if (watermark.Node.Length > 0)
            {
                vector[watermark.Node] = seq;
            }
            return new LiveWatermark(epoch, watermark.Node, seq, vector);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private IReadOnlyList<KeyValuePair<string, LiveQueryFrame>>? ReadQueries()
        {
            if (_reader.TokenType != JsonTokenType.StartObject)
            {
                return Fail<IReadOnlyList<KeyValuePair<string, LiveQueryFrame>>>("The live frame 'q' member must be an object.");
            }
            KeyValuePair<string, LiveQueryFrame>? first = null;
            List<KeyValuePair<string, LiveQueryFrame>>? list = null;
            while (_reader.Read() && _reader.TokenType != JsonTokenType.EndObject)
            {
                var queryName = ReadCachedString(ref _reader, ref t_lastQueryBytes, ref t_lastQueryString);
                if (!_reader.Read())
                {
                    return Fail<IReadOnlyList<KeyValuePair<string, LiveQueryFrame>>>("The live event data is not valid JSON.");
                }
                if (ReadQuery(queryName) is not { } frame)
                {
                    return null;
                }
                var pair = new KeyValuePair<string, LiveQueryFrame>(queryName, frame);
                if (list is not null)
                {
                    list.Add(pair);
                }
                else if (first is { } prev)
                {
                    list = [prev, pair];
                }
                else
                {
                    first = pair;
                }
                if (_finishedFrame)
                {
                    break;
                }
            }
            if (list is not null)
            {
                return list;
            }
            return first is { } single ? [single] : Array.Empty<KeyValuePair<string, LiveQueryFrame>>();
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private LiveQueryFrame? ReadQuery(string queryName)
        {
            if (_reader.TokenType != JsonTokenType.StartObject)
            {
                return Fail<LiveQueryFrame>("Each live query frame must be an object.");
            }
            string? digest = null;
            var reset = false;
            var hasTotal = false;
            long? total = null;
            IReadOnlyList<string>? removed = null;
            IReadOnlyList<LiveRowChange>? changed = null;
            IReadOnlyList<LiveWireRow>? put = null;
            IReadOnlyList<LiveRowMove>? moved = null;
            IReadOnlyList<IReadOnlyDictionary<string, JsonElement>>? aggregate = null;
            while (_reader.Read() && _reader.TokenType != JsonTokenType.EndObject)
            {
                var prop = _reader.ValueSpan;
                if (!_reader.Read())
                {
                    return Fail<LiveQueryFrame>("The live event data is not valid JSON.");
                }
                switch (prop.Length)
                {
                    case 1 when prop[0] == (byte)'d':
                        digest = _reader.TokenType == JsonTokenType.String ? _reader.GetString() : null;
                        if (_reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                        {
                            _reader.Skip();
                        }
                        break;
                    case 2 when prop[0] == (byte)'r' && prop[1] == (byte)'m':
                        removed = ReadRemoved();
                        if (removed is null)
                        {
                            return null;
                        }
                        break;
                    case 2 when prop[0] == (byte)'m' && prop[1] == (byte)'v':
                        moved = ReadMoved();
                        if (moved is null)
                        {
                            return null;
                        }
                        break;
                    case 3 when prop.SequenceEqual("chg"u8):
                        changed = ReadChanged();
                        if (changed is null)
                        {
                            return null;
                        }
                        break;
                    case 3 when prop.SequenceEqual("put"u8):
                        put = ReadPut();
                        if (put is null)
                        {
                            return null;
                        }
                        break;
                    case 3 when prop.SequenceEqual("agg"u8):
                        if (_reader.TokenType != JsonTokenType.Null)
                        {
                            aggregate = ReadAggregate(queryName);
                            if (aggregate is null)
                            {
                                return null;
                            }
                            if (_finishedFrame)
                            {
                                return new LiveQueryFrame(
                                    digest,
                                    reset,
                                    hasTotal,
                                    total,
                                    removed ?? Array.Empty<string>(),
                                    changed ?? Array.Empty<LiveRowChange>(),
                                    put ?? Array.Empty<LiveWireRow>(),
                                    moved ?? Array.Empty<LiveRowMove>(),
                                    aggregate,
                                    _data);
                            }
                        }
                        break;
                    case 5 when prop.SequenceEqual("reset"u8):
                        reset = _reader.TokenType == JsonTokenType.True;
                        if (_reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                        {
                            _reader.Skip();
                        }
                        break;
                    case 5 when prop.SequenceEqual("total"u8):
                        hasTotal = true;
                        if (_reader.TokenType == JsonTokenType.Null)
                        {
                            total = null;
                        }
                        else if (_reader.TokenType == JsonTokenType.Number && _reader.TryGetInt64(out var count))
                        {
                            total = count;
                        }
                        else
                        {
                            return Fail<LiveQueryFrame>("The live query 'total' must be an integer.");
                        }
                        break;
                    default:
                        _reader.Skip();
                        break;
                }
            }
            return new LiveQueryFrame(
                digest,
                reset,
                hasTotal,
                total,
                removed ?? Array.Empty<string>(),
                changed ?? Array.Empty<LiveRowChange>(),
                put ?? Array.Empty<LiveWireRow>(),
                moved ?? Array.Empty<LiveRowMove>(),
                aggregate,
                _data);
        }

    }
}
