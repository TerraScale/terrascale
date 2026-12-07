using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using TerraScale.Engine.Live;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Features.Live;

public sealed record LiveRequestBody(
    IReadOnlyDictionary<string, LiveQueryBody?>? Queries = null,
    IReadOnlyDictionary<string, LiveResumeBody?>? Resume = null);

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

public static class LiveWire
{
    private const string SetOp = "=";
    private const string UnsetOp = "-";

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

    public static string LiveFrame(LiveWatermark watermark, IReadOnlyList<LiveFrameQuery> queries)
    {
        ArgumentNullException.ThrowIfNull(watermark);
        ArgumentNullException.ThrowIfNull(queries);
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("w");
            WriteWatermark(writer, watermark);
            writer.WritePropertyName("q");
            writer.WriteStartObject();
            for (var i = 0; i < queries.Count; i++)
            {
                writer.WritePropertyName(queries[i].Alias);
                WriteDelta(writer, queries[i].Delta);
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static string Error(string alias, LiveQueryError error)
    {
        ArgumentNullException.ThrowIfNull(alias);
        ArgumentNullException.ThrowIfNull(error);
        var buffer = new ArrayBufferWriter<byte>(128);
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("q", alias);
            writer.WriteString("code", error.Code);
            writer.WriteString("message", error.Message);
            writer.WriteBoolean("retryable", error.Retryable);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static string Termination(string reason)
    {
        ArgumentException.ThrowIfNullOrEmpty(reason);
        var buffer = new ArrayBufferWriter<byte>(64);
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("reason", reason);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static string Serialize(Action<Utf8JsonWriter> write)
    {
        ArgumentNullException.ThrowIfNull(write);
        var buffer = new ArrayBufferWriter<byte>(128);
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            write(writer);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static long FrameBytes(string eventType, string? eventId, string data) =>
        7 + Encoding.UTF8.GetByteCount(eventType) + 1
        + (eventId is null ? 0 : 4 + Encoding.UTF8.GetByteCount(eventId) + 1)
        + 6 + Encoding.UTF8.GetByteCount(data) + 2;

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
