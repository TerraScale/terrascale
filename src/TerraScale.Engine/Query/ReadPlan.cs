using System.Text.Json;

namespace TerraScale.Engine.Query;

public sealed record ReadPlan(
    string Access,
    string? Index,
    bool Covering,
    bool Sorted,
    string? Warning,
    string Summary)
{
    public const string ScanAccess = "scan";
    public const string IndexScanAccess = "indexScan";
    public const string IndexSearchAccess = "indexSearch";
    public const string IdAccess = "id";
    public const string ReadsDocumentsWarning = "aggregate_reads_documents";
    public const string ScansCollectionWarning = "aggregate_scans_collection";

    public static void Write(Utf8JsonWriter writer, ReadPlan value)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        writer.WriteStartObject();
        writer.WriteString("access"u8, value.Access);
        if (value.Index is { } index) { writer.WriteString("index"u8, index); } else { writer.WriteNull("index"u8); }
        writer.WriteBoolean("covering"u8, value.Covering);
        writer.WriteBoolean("sorted"u8, value.Sorted);
        if (value.Warning is { } warning) { writer.WriteString("warning"u8, warning); } else { writer.WriteNull("warning"u8); }
        writer.WriteString("summary"u8, value.Summary);
        writer.WriteEndObject();
    }

    public static ReadPlan? Read(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.Null) { return null; }
        using var doc = JsonDocument.ParseValue(ref reader);
        var root = doc.RootElement;
        return root.ValueKind != JsonValueKind.Object
            ? null
            : new ReadPlan(
                Text(root, "access") ?? ScanAccess,
                Text(root, "index"),
                Flag(root, "covering"),
                Flag(root, "sorted"),
                Text(root, "warning"),
                Text(root, "summary") ?? string.Empty);
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool Flag(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
}
