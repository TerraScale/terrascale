using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Tiering;

public static class SystemDocuments
{
    internal static async ValueTask<SystemStorageError?> CollectAsync<T>(
        DocumentEngine engine,
        string collection,
        QueryRequest query,
        List<T> items,
        Func<StoredDocument, T> convert,
        long? maxRows,
        CancellationToken cancellationToken)
    {
        var remaining = maxRows ?? long.MaxValue;
        string? cursor = null;
        do
        {
            var request = query with { Cursor = cursor, Limit = (int)Math.Min(query.Limit, remaining) };
            var result = await engine.QueryAsync(SystemStore.SystemDb, collection, request, cancellationToken);
            var failure = result switch
            {
                QueryResponse page => Append(page),
                CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' is missing; call InitializeAsync first."),
                EngineValidationFailure v => new SystemStorageError(v.Message),
                StorageFailure s => new SystemStorageError(s.Detail),
            };
            if (failure is not null)
            {
                return failure;
            }
        }
        while (remaining > 0 && cursor is { Length: > 0 });

        return null;

        SystemStorageError? Append(QueryResponse page)
        {
            items.AddRange(page.Items.Select(convert));
            remaining -= page.Items.Count;
            cursor = page.Items.Count == page.Limit ? page.NextCursor : null;
            return null;
        }
    }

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
