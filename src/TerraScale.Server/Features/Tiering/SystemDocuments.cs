using System.Globalization;
using System.Text.Json;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Tiering;

public static class SystemDocuments
{
    public static JsonElement BuildJson(Dictionary<string, object?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(values, ServerJson.Options);
        using var document = JsonDocument.Parse(bytes);
        return document.RootElement.Clone();
    }

    public static JsonElement ToElement(string value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, ServerJson.Options);
        using var document = JsonDocument.Parse(bytes);
        return document.RootElement.Clone();
    }

    public static string Timestamp(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    public static string? ReadString(StoredDocument document, string field) =>
        document.Data.TryGetValue(field, out var element) && element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : null;

    public static string ReadRequiredString(StoredDocument document, string field) =>
        ReadString(document, field) ?? string.Empty;

    public static long ReadLong(StoredDocument document, string field) =>
        document.Data.TryGetValue(field, out var element)
        && element.ValueKind == JsonValueKind.Number
        && element.TryGetInt64(out var value)
            ? value
            : 0L;

    public static DateTimeOffset? ReadTimestamp(StoredDocument document, string field) =>
        ReadString(document, field) is { Length: > 0 } text
        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;
}
