using System.Text.Json;

namespace TerraScale.Engine.Query;

public sealed record AggregateExplain(
    string Access,
    string? Index,
    bool Covering,
    bool SortsGroups,
    string? Warning,
    string? WarningMessage)
{
    public const string ScanAccess = "scan";
    public const string IndexScanAccess = "indexScan";
    public const string IndexSearchAccess = "indexSearch";
    public const string IdAccess = "id";
    public const string ReadsDocumentsWarning = "aggregate_reads_documents";
    public const string ScansCollectionWarning = "aggregate_scans_collection";

    public static void Write(Utf8JsonWriter writer, AggregateExplain value)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        writer.WriteStartObject();
        writer.WriteString("access"u8, value.Access);
        if (value.Index is { } index) { writer.WriteString("index"u8, index); } else { writer.WriteNull("index"u8); }
        writer.WriteBoolean("covering"u8, value.Covering);
        writer.WriteBoolean("sortsGroups"u8, value.SortsGroups);
        if (value.Warning is { } warning) { writer.WriteString("warning"u8, warning); } else { writer.WriteNull("warning"u8); }
        if (value.WarningMessage is { } message) { writer.WriteString("warningMessage"u8, message); } else { writer.WriteNull("warningMessage"u8); }
        writer.WriteEndObject();
    }

    public static AggregateExplain? Read(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.Null) { return null; }
        using var doc = JsonDocument.ParseValue(ref reader);
        var root = doc.RootElement;
        return root.ValueKind != JsonValueKind.Object
            ? null
            : new AggregateExplain(
                Text(root, "access") ?? ScanAccess,
                Text(root, "index"),
                Flag(root, "covering"),
                Flag(root, "sortsGroups"),
                Text(root, "warning"),
                Text(root, "warningMessage"));
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool Flag(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
}
