using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using TerraScale.Endpoints;
using TerraScale.Engine.Live;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Features.Live;

public sealed record LiveRequestBody(
    IReadOnlyDictionary<string, LiveQueryBody?>? Queries = null,
    IReadOnlyDictionary<string, LiveResumeBody?>? Resume = null,
    long? MaxEventBytes = null);

public sealed record LiveQueryBody(
    string? Collection = null,
    FilterNode? Where = null,
    IReadOnlyList<SortSpec>? Sort = null,
    IReadOnlyList<IncludeSpec>? Include = null,
    IReadOnlyList<string>? Select = null,
    int? Limit = null,
    int? Offset = null,
    string? Cursor = null,
    bool? Total = null,
    bool? IncludeTotal = null,
    string? Id = null,
    AggregateRequest? Aggregate = null,
    JsonElement? Search = null);

public sealed record LiveResumeBody(
    [property: JsonPropertyName("d")] string? Digest = null,
    IReadOnlyDictionary<string, string>? Rows = null);

public readonly record struct LiveFrameQuery(string Alias, LiveQueryDelta Delta);

public readonly record struct LiveCut(string Alias, LiveWatermark Through);

public readonly record struct LiveFrameEntry(string Alias, ReadOnlyMemory<byte> Value);

public sealed record LiveFrameBuild(ArrayBufferWriter<byte> Buffer, LiveFrameEntry[] Entries)
{
    public string Text => Encoding.UTF8.GetString(Buffer.WrittenSpan);
}

public static class LiveEvents
{
    public const string Live = "live";

    public const string Error = "error";

    public const string Revoked = "revoked";

    public const string Closed = "closed";

    public const string Shutdown = "shutdown";
}

public static class LiveReasons
{
    public const string ApiKeyRevoked = "api_key_revoked";

    public const string SessionRevoked = "session_revoked";

    public const string DatabaseDeleted = "database_deleted";

    public const string QuotaExceeded = "quota_exceeded";
}

public static class LiveStreamCodes
{
    public const string EventTooLarge = "event_too_large";
}

public static class LiveWire
{
    private const string SetOp = "=";
    private const string UnsetOp = "-";
    private const int MaxRetainedBufferBytes = 64 * 1024;

    [ThreadStatic]
    private static ArrayBufferWriter<byte>? _tlsBuffer;

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Indented = false,
        SkipValidation = false,
    };

    public static string EventId(LiveWatermark watermark)
    {
        ArgumentNullException.ThrowIfNull(watermark);
        return string.Create(CultureInfo.InvariantCulture, $"{watermark.NodeId}:{watermark.RestoreEpoch}:{watermark.Seq}");
    }

    public static bool SameWatermark(LiveWatermark? sent, LiveWatermark current)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (sent is null)
        {
            return false;
        }

        if (ReferenceEquals(sent, current))
        {
            return true;
        }

        if (sent.Seq != current.Seq
            || sent.RestoreEpoch != current.RestoreEpoch
            || !string.Equals(sent.NodeId, current.NodeId, StringComparison.Ordinal)
            || sent.VersionVector.Count != current.VersionVector.Count)
        {
            return false;
        }

        foreach (var (node, seq) in current.VersionVector)
        {
            if (!sent.VersionVector.TryGetValue(node, out var previous) || previous != seq)
            {
                return false;
            }
        }

        return true;
    }

    public static string LiveFrame(LiveWatermark watermark, IReadOnlyList<LiveCut> cuts, string? streamId, IReadOnlyList<LiveFrameQuery> queries)
    {
        ArgumentNullException.ThrowIfNull(watermark);
        ArgumentNullException.ThrowIfNull(cuts);
        ArgumentNullException.ThrowIfNull(queries);
        var buffer = AcquireBuffer(256);
        try
        {
            WriteFrame(buffer, watermark, cuts, streamId, queries, null);
            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
        finally
        {
            ReleaseBuffer(buffer);
        }
    }

    public static async ValueTask<long> SendLiveFrameAsync(
        SseClient sse,
        LiveWatermark watermark,
        IReadOnlyList<LiveCut> cuts,
        string? streamId,
        IReadOnlyList<LiveFrameQuery> queries,
        string? eventId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sse);
        ArgumentNullException.ThrowIfNull(watermark);
        ArgumentNullException.ThrowIfNull(cuts);
        ArgumentNullException.ThrowIfNull(queries);
        var (rented, length) = SerializePooled(256, buffer => WriteFrame(buffer, watermark, cuts, streamId, queries, null));
        try
        {
            await sse.SendEventUtf8Async(LiveEvents.Live, rented.AsMemory(0, length), eventId, cancellationToken: cancellationToken);
            return EventBytes(LiveEvents.Live, eventId, length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public static LiveFrameBuild BuildFrame(LiveWatermark watermark, IReadOnlyList<LiveCut> cuts, string? streamId, IReadOnlyList<LiveFrameQuery> queries)
    {
        ArgumentNullException.ThrowIfNull(watermark);
        ArgumentNullException.ThrowIfNull(cuts);
        ArgumentNullException.ThrowIfNull(queries);
        var buffer = new ArrayBufferWriter<byte>(256);
        var ranges = new (int Start, int End)[queries.Count];
        WriteFrame(buffer, watermark, cuts, streamId, queries, ranges);
        var memory = buffer.WrittenMemory;
        var entries = new LiveFrameEntry[queries.Count];
        for (var i = 0; i < queries.Count; i++)
        {
            entries[i] = new LiveFrameEntry(queries[i].Alias, memory[ranges[i].Start..ranges[i].End]);
        }

        return new LiveFrameBuild(buffer, entries);
    }

    public static string AssembleFrame(LiveWatermark watermark, IReadOnlyList<LiveCut> cuts, string? streamId, IReadOnlyList<LiveFrameEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(watermark);
        ArgumentNullException.ThrowIfNull(cuts);
        ArgumentNullException.ThrowIfNull(entries);
        var buffer = AcquireBuffer(256);
        try
        {
            WriteAssembledFrame(buffer, watermark, cuts, streamId, entries);
            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
        finally
        {
            ReleaseBuffer(buffer);
        }
    }

    public static async ValueTask<long> SendAssembledFrameAsync(
        SseClient sse,
        LiveWatermark watermark,
        IReadOnlyList<LiveCut> cuts,
        string? streamId,
        IReadOnlyList<LiveFrameEntry> entries,
        string? eventId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sse);
        ArgumentNullException.ThrowIfNull(watermark);
        ArgumentNullException.ThrowIfNull(cuts);
        ArgumentNullException.ThrowIfNull(entries);
        var (rented, length) = SerializePooled(256, buffer => WriteAssembledFrame(buffer, watermark, cuts, streamId, entries));
        try
        {
            await sse.SendEventUtf8Async(LiveEvents.Live, rented.AsMemory(0, length), eventId, cancellationToken: cancellationToken);
            return EventBytes(LiveEvents.Live, eventId, length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static void WriteAssembledFrame(
        ArrayBufferWriter<byte> buffer,
        LiveWatermark watermark,
        IReadOnlyList<LiveCut> cuts,
        string? streamId,
        IReadOnlyList<LiveFrameEntry> entries)
    {
        using var writer = new Utf8JsonWriter(buffer, WriterOptions);
        WriteHead(writer, watermark, cuts, streamId);
        for (var i = 0; i < entries.Count; i++)
        {
            writer.WritePropertyName(entries[i].Alias);
            writer.WriteRawValue(entries[i].Value.Span, skipInputValidation: true);
        }

        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    public static long EmptyFrameBytes(LiveWatermark watermark, IReadOnlyList<LiveCut> cuts, string? streamId)
    {
        ArgumentNullException.ThrowIfNull(watermark);
        ArgumentNullException.ThrowIfNull(cuts);
        var buffer = AcquireBuffer(256);
        try
        {
            using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
            {
                WriteHead(writer, watermark, cuts, streamId);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            return buffer.WrittenCount;
        }
        finally
        {
            ReleaseBuffer(buffer);
        }
    }

    public static long EntryBytes(LiveFrameEntry entry, bool first) => (first ? 0 : 1) + entry.Alias.Length + 3 + entry.Value.Length;

    public static bool Older(LiveWatermark candidate, LiveWatermark than)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(than);
        return candidate.RestoreEpoch < than.RestoreEpoch || (candidate.RestoreEpoch == than.RestoreEpoch && candidate.Seq < than.Seq);
    }

    public static LiveWatermark Lowest(LiveWatermark lowest, IReadOnlyList<LiveWatermark?> cuts)
    {
        ArgumentNullException.ThrowIfNull(lowest);
        ArgumentNullException.ThrowIfNull(cuts);
        Dictionary<string, long>? vector = null;
        for (var i = 0; i < cuts.Count; i++)
        {
            if (cuts[i] is not { } cut || ReferenceEquals(cut, lowest))
            {
                continue;
            }

            foreach (var (node, seq) in lowest.VersionVector)
            {
                var reached = cut.VersionVector.TryGetValue(node, out var value) ? value : 0;
                if (reached < (vector is null ? seq : vector[node]))
                {
                    vector ??= new Dictionary<string, long>(lowest.VersionVector, StringComparer.Ordinal);
                    vector[node] = reached;
                }
            }
        }

        return vector is null ? lowest : lowest with { VersionVector = vector };
    }

    public static string Error(string alias, LiveQueryError error)
    {
        ArgumentNullException.ThrowIfNull(alias);
        ArgumentNullException.ThrowIfNull(error);
        var buffer = AcquireBuffer(128);
        try
        {
            WriteError(buffer, alias, error);
            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
        finally
        {
            ReleaseBuffer(buffer);
        }
    }

    public static async ValueTask<long> SendErrorAsync(
        SseClient sse,
        string alias,
        LiveQueryError error,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sse);
        ArgumentNullException.ThrowIfNull(alias);
        ArgumentNullException.ThrowIfNull(error);
        var (rented, length) = SerializePooled(128, buffer => WriteError(buffer, alias, error));
        try
        {
            await sse.SendEventUtf8Async(LiveEvents.Error, rented.AsMemory(0, length), cancellationToken: cancellationToken);
            return EventBytes(LiveEvents.Error, null, length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public static LiveQueryError EventTooLarge(long limit) => new(
        LiveStreamCodes.EventTooLarge,
        $"This live query's result does not fit in one event of {limit} bytes, the maxEventBytes this stream announced; it is retried when the result changes. Narrow the query or raise maxEventBytes.",
        Retryable: true);

    public static string Termination(string reason)
    {
        ArgumentException.ThrowIfNullOrEmpty(reason);
        var buffer = AcquireBuffer(64);
        try
        {
            WriteTermination(buffer, reason);
            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
        finally
        {
            ReleaseBuffer(buffer);
        }
    }

    public static async ValueTask<long> SendTerminationAsync(
        SseClient sse,
        string eventType,
        string reason,
        TimeSpan? retry = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sse);
        ArgumentException.ThrowIfNullOrEmpty(eventType);
        ArgumentException.ThrowIfNullOrEmpty(reason);
        var (rented, length) = SerializePooled(64, buffer => WriteTermination(buffer, reason));
        try
        {
            await sse.SendEventUtf8Async(eventType, rented.AsMemory(0, length), retry: retry, cancellationToken: cancellationToken);
            return EventBytes(eventType, null, length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public static string Serialize(Action<Utf8JsonWriter> write)
    {
        ArgumentNullException.ThrowIfNull(write);
        var buffer = AcquireBuffer(128);
        try
        {
            using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
            {
                write(writer);
            }

            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
        finally
        {
            ReleaseBuffer(buffer);
        }
    }

    public static long FrameBytes(string eventType, string? eventId, string data) =>
        EventBytes(eventType, eventId, Encoding.UTF8.GetByteCount(data));

    public static long FrameBytes(string eventType, string? eventId, int utf8DataBytes) =>
        EventBytes(eventType, eventId, utf8DataBytes);

    public static long EventBytes(string eventType, string? eventId, long dataBytes) =>
        7 + Encoding.UTF8.GetByteCount(eventType) + 1
        + (eventId is null ? 0 : 4 + Encoding.UTF8.GetByteCount(eventId) + 1)
        + 6 + dataBytes + 2;

    private static ArrayBufferWriter<byte> AcquireBuffer(int initialCapacity)
    {
        var buffer = _tlsBuffer;
        if (buffer is not null)
        {
            _tlsBuffer = null;
            buffer.ResetWrittenCount();
            return buffer;
        }

        return new ArrayBufferWriter<byte>(initialCapacity);
    }

    private static void ReleaseBuffer(ArrayBufferWriter<byte> buffer)
    {
        if (buffer.Capacity <= MaxRetainedBufferBytes)
        {
            buffer.ResetWrittenCount();
            _tlsBuffer = buffer;
        }
    }

    private static (byte[] Buffer, int Length) SerializePooled(int initialCapacity, Action<ArrayBufferWriter<byte>> write)
    {
        var buffer = AcquireBuffer(initialCapacity);
        try
        {
            write(buffer);
            var span = buffer.WrittenSpan;
            var rented = ArrayPool<byte>.Shared.Rent(span.Length);
            span.CopyTo(rented);
            return (rented, span.Length);
        }
        finally
        {
            ReleaseBuffer(buffer);
        }
    }

    private static void WriteError(ArrayBufferWriter<byte> buffer, string alias, LiveQueryError error)
    {
        using var writer = new Utf8JsonWriter(buffer, WriterOptions);
        writer.WriteStartObject();
        writer.WriteString("q", alias);
        writer.WriteString("code", error.Code);
        writer.WriteString("message", error.Message);
        writer.WriteBoolean("retryable", error.Retryable);
        writer.WriteEndObject();
    }

    private static void WriteTermination(ArrayBufferWriter<byte> buffer, string reason)
    {
        using var writer = new Utf8JsonWriter(buffer, WriterOptions);
        writer.WriteStartObject();
        writer.WriteString("reason", reason);
        writer.WriteEndObject();
    }

    public static void WriteRow(Utf8JsonWriter writer, LiveRowSnapshot row)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(row);
        writer.WriteStartObject();
        writer.WriteString("id", row.Id);
        writer.WriteString("h", row.Hash);
        writer.WriteString("createdAt", row.CreatedAt);
        writer.WriteString("updatedAt", row.UpdatedAt);
        writer.WritePropertyName("data");
        WriteFields(writer, row.Data);
        writer.WriteEndObject();
    }

    public static void WriteDocument(Utf8JsonWriter writer, LiveRowSnapshot row)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(row);
        writer.WriteStartObject();
        writer.WriteString("id", row.Id);
        writer.WriteString("createdAt", row.CreatedAt);
        writer.WriteString("updatedAt", row.UpdatedAt);
        writer.WritePropertyName("data");
        WriteFields(writer, row.Data);
        writer.WriteEndObject();
    }

    public static void WriteFields(Utf8JsonWriter writer, IReadOnlyDictionary<string, JsonElement> fields)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(fields);
        writer.WriteStartObject();
        foreach (var (key, value) in fields)
        {
            writer.WritePropertyName(key);
            WriteValue(writer, value);
        }

        writer.WriteEndObject();
    }

    public static void WriteValue(Utf8JsonWriter writer, JsonElement value)
    {
        ArgumentNullException.ThrowIfNull(writer);
        if (value.ValueKind == JsonValueKind.Undefined)
        {
            writer.WriteNullValue();
            return;
        }

        value.WriteTo(writer);
    }

    private static void WriteFrame(
        ArrayBufferWriter<byte> buffer,
        LiveWatermark watermark,
        IReadOnlyList<LiveCut> cuts,
        string? streamId,
        IReadOnlyList<LiveFrameQuery> queries,
        (int Start, int End)[]? ranges)
    {
        using var writer = new Utf8JsonWriter(buffer, WriterOptions);
        WriteHead(writer, watermark, cuts, streamId);
        for (var i = 0; i < queries.Count; i++)
        {
            writer.WritePropertyName(queries[i].Alias);
            var start = (int)(writer.BytesCommitted + writer.BytesPending);
            WriteDelta(writer, queries[i].Delta);
            if (ranges is not null)
            {
                ranges[i] = (start, (int)(writer.BytesCommitted + writer.BytesPending));
            }
        }

        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteHead(Utf8JsonWriter writer, LiveWatermark watermark, IReadOnlyList<LiveCut> cuts, string? streamId)
    {
        writer.WriteStartObject();
        writer.WritePropertyName("w");
        WriteWatermark(writer, watermark);
        if (cuts.Count > 0)
        {
            writer.WritePropertyName("c");
            writer.WriteStartObject();
            for (var i = 0; i < cuts.Count; i++)
            {
                writer.WritePropertyName(cuts[i].Alias);
                WriteCut(writer, watermark, cuts[i].Through);
            }

            writer.WriteEndObject();
        }

        if (streamId is not null)
        {
            writer.WriteString("sid", streamId);
        }

        writer.WritePropertyName("q");
        writer.WriteStartObject();
    }

    private static void WriteCut(Utf8JsonWriter writer, LiveWatermark watermark, LiveWatermark cut)
    {
        writer.WriteStartObject();
        writer.WriteNumber("s", cut.Seq);
        if (cut.RestoreEpoch != watermark.RestoreEpoch)
        {
            writer.WriteNumber("e", cut.RestoreEpoch);
        }

        var open = false;
        foreach (var (node, seq) in cut.VersionVector)
        {
            if (string.Equals(node, watermark.NodeId, StringComparison.Ordinal)
                || (watermark.VersionVector.TryGetValue(node, out var known) && known == seq))
            {
                continue;
            }

            OpenVector(writer, ref open);
            writer.WriteNumber(node, seq);
        }

        foreach (var node in watermark.VersionVector.Keys)
        {
            if (!string.Equals(node, watermark.NodeId, StringComparison.Ordinal) && !cut.VersionVector.ContainsKey(node))
            {
                OpenVector(writer, ref open);
                writer.WriteNumber(node, 0);
            }
        }

        if (open)
        {
            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    private static void OpenVector(Utf8JsonWriter writer, ref bool open)
    {
        if (!open)
        {
            writer.WritePropertyName("vv");
            writer.WriteStartObject();
            open = true;
        }
    }

    private static void WriteWatermark(Utf8JsonWriter writer, LiveWatermark watermark)
    {
        writer.WriteStartObject();
        writer.WriteNumber("e", watermark.RestoreEpoch);
        writer.WriteString("n", watermark.NodeId);
        writer.WriteNumber("s", watermark.Seq);
        writer.WritePropertyName("vv");
        writer.WriteStartObject();
        foreach (var (node, seq) in watermark.VersionVector)
        {
            writer.WriteNumber(node, seq);
        }

        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteDelta(Utf8JsonWriter writer, LiveQueryDelta delta)
    {
        writer.WriteStartObject();
        writer.WriteString("d", delta.Digest);
        if (delta.Reset)
        {
            writer.WriteBoolean("reset", true);
        }

        if (delta.Total is { } total)
        {
            writer.WriteNumber("total", total);
        }

        if (delta.Removed.Count > 0)
        {
            writer.WriteStartArray("rm");
            for (var i = 0; i < delta.Removed.Count; i++)
            {
                writer.WriteStringValue(delta.Removed[i]);
            }

            writer.WriteEndArray();
        }

        if (delta.Put.Count > 0)
        {
            writer.WriteStartArray("put");
            for (var i = 0; i < delta.Put.Count; i++)
            {
                WriteRow(writer, delta.Put[i]);
            }

            writer.WriteEndArray();
        }

        if (delta.Changed.Count > 0)
        {
            writer.WriteStartArray("chg");
            for (var i = 0; i < delta.Changed.Count; i++)
            {
                WriteChange(writer, delta.Changed[i]);
            }

            writer.WriteEndArray();
        }

        if (delta.Moved.Count > 0)
        {
            writer.WriteStartArray("mv");
            for (var i = 0; i < delta.Moved.Count; i++)
            {
                writer.WriteStartArray();
                writer.WriteStringValue(delta.Moved[i].Id);
                if (delta.Moved[i].AfterId is { } after)
                {
                    writer.WriteStringValue(after);
                }
                else
                {
                    writer.WriteNullValue();
                }

                writer.WriteEndArray();
            }

            writer.WriteEndArray();
        }

        if (delta.AggregateRows is { } rows)
        {
            writer.WriteStartArray("agg");
            for (var i = 0; i < rows.Count; i++)
            {
                WriteFields(writer, rows[i]);
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    private static void WriteChange(Utf8JsonWriter writer, LiveRowChange change)
    {
        writer.WriteStartArray();
        writer.WriteStringValue(change.Id);
        writer.WriteStringValue(change.Hash);
        writer.WriteStartArray();
        for (var i = 0; i < change.Ops.Count; i++)
        {
            WriteOp(writer, change.Ops[i]);
        }

        writer.WriteEndArray();
        writer.WriteEndArray();
    }

    private static void WriteOp(Utf8JsonWriter writer, LiveFieldOp op)
    {
        (string Code, IReadOnlyList<string> Path, JsonElement? Value) parts = op switch
        {
            LiveFieldSet set => (SetOp, set.Path, set.Value),
            LiveFieldUnset unset => (UnsetOp, unset.Path, null),
        };
        writer.WriteStartArray();
        writer.WriteStringValue(parts.Code);
        WritePath(writer, parts.Path);
        if (parts.Value is { } value)
        {
            WriteValue(writer, value);
        }

        writer.WriteEndArray();
    }

    private static void WritePath(Utf8JsonWriter writer, IReadOnlyList<string> path)
    {
        writer.WriteStartArray();
        for (var i = 0; i < path.Count; i++)
        {
            writer.WriteStringValue(path[i]);
        }

        writer.WriteEndArray();
    }
}
