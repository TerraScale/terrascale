using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TerraScale.Engine.Query;

public sealed class AggregateResponseJsonConverter : JsonConverter<AggregateResponse>
{
    public override AggregateResponse? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("Expected JSON object for AggregateResponse.");
        }

        IReadOnlyList<IReadOnlyDictionary<string, JsonElement>>? rows = null;
        ReadPlan? plan = null;
        var numbers = AggregateNumbers.Json;
        string? nextCursor = null;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                return new AggregateResponse(rows!, plan, numbers, nextCursor);
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw new JsonException("Expected property name in AggregateResponse.");
            }

            var name = reader.GetString();
            if (!reader.Read())
            {
                throw new JsonException("Unexpected end of JSON in AggregateResponse.");
            }

            if (string.Equals(name, "rows", StringComparison.OrdinalIgnoreCase))
            {
                rows = AggregateRowsJsonConverter.ReadRows(ref reader);
            }
            else if (string.Equals(name, "plan", StringComparison.OrdinalIgnoreCase)) { plan = ReadPlan.Read(ref reader); }
            else if (string.Equals(name, "numbers", StringComparison.OrdinalIgnoreCase)) { numbers = reader.GetString() == "Text" ? AggregateNumbers.Text : AggregateNumbers.Json; }
            else if (string.Equals(name, "nextCursor", StringComparison.OrdinalIgnoreCase)) { nextCursor = reader.TokenType == JsonTokenType.String ? reader.GetString() : null; }
            else
            {
                reader.Skip();
            }
        }

        throw new JsonException("Unexpected end of JSON in AggregateResponse.");
    }

    public static bool TryWriteDirect(IBufferWriter<byte> destination, AggregateResponse value)
    {
        if (value is not { Rows: { } rows, Plan: null, Numbers: AggregateNumbers.Json, NextCursor: null } || !CanWriteDirect(rows))
        {
            return false;
        }

        WriteDirect(destination, rows);
        return true;
    }

    public override void Write(Utf8JsonWriter writer, AggregateResponse value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(options);
        var camelCase = ReferenceEquals(options.PropertyNamingPolicy, JsonNamingPolicy.CamelCase);
        if (camelCase && !options.WriteIndented && value is { Rows: { } rows, Plan: null, Numbers: AggregateNumbers.Json, NextCursor: null } && CanWriteDirect(rows))
        {
            var buf = EngineJson.AcquireBuffer();
            try
            {
                WriteDirect(buf, rows);
                writer.WriteRawValue(buf.WrittenSpan, skipInputValidation: true);
            }
            finally
            {
                EngineJson.ReleaseBuffer(buf);
            }

            return;
        }

        var ignoreNull = StoredDocumentJsonConverter.IgnoreNull(options);
        writer.WriteStartObject();
        if (value.Rows is not null)
        {
            if (camelCase)
            {
                writer.WritePropertyName("rows"u8);
            }
            else
            {
                writer.WritePropertyName(StoredDocumentJsonConverter.PropertyName(options, "Rows"));
            }

            AggregateRowsJsonConverter.WriteRows(writer, value.Rows);
            if (value.Numbers == AggregateNumbers.Text) { writer.WriteString(camelCase ? "numbers" : StoredDocumentJsonConverter.PropertyName(options, "Numbers"), "Text"); }
            if (value.Plan is { } plan) { writer.WritePropertyName(camelCase ? "plan" : StoredDocumentJsonConverter.PropertyName(options, "Plan")); ReadPlan.Write(writer, plan); }
            if (value.NextCursor is { } cursor) { writer.WriteString(camelCase ? "nextCursor" : StoredDocumentJsonConverter.PropertyName(options, "NextCursor"), cursor); }
        }
        else if (!ignoreNull)
        {
            if (camelCase)
            {
                writer.WriteNull("rows"u8);
            }
            else
            {
                writer.WriteNull(StoredDocumentJsonConverter.PropertyName(options, "Rows"));
            }
        }

        writer.WriteEndObject();
    }

    private static bool CanWriteDirect(IReadOnlyList<IReadOnlyDictionary<string, JsonElement>> rows)
    {
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row is not null && row is not RawJsonDocumentData)
            {
                return false;
            }
        }

        return true;
    }

    private static void WriteDirect(IBufferWriter<byte> destination, IReadOnlyList<IReadOnlyDictionary<string, JsonElement>> rows)
    {
        var dst = destination.GetSpan(rows.Count > 0 ? Math.Min(Math.Max(rows.Count * 128, 256), 32768) : 32);
        "{\"rows\":["u8.CopyTo(dst);
        var pos = 9;
        for (var i = 0; i < rows.Count; i++)
        {
            if (i > 0)
            {
                StoredDocumentJsonConverter.EnsureSpan(destination, ref dst, ref pos, 1);
                dst[pos++] = (byte)',';
            }

            if (rows[i] is RawJsonDocumentData raw)
            {
                var rawJson = raw.Utf8Json;
                StoredDocumentJsonConverter.EnsureSpan(destination, ref dst, ref pos, rawJson.Length);
                rawJson.CopyTo(dst.Slice(pos));
                pos += rawJson.Length;
            }
            else
            {
                StoredDocumentJsonConverter.EnsureSpan(destination, ref dst, ref pos, 4);
                "null"u8.CopyTo(dst.Slice(pos));
                pos += 4;
            }
        }

        StoredDocumentJsonConverter.EnsureSpan(destination, ref dst, ref pos, 2);
        dst[pos++] = (byte)']';
        dst[pos++] = (byte)'}';
        destination.Advance(pos);
    }
}
