using System.Globalization;
using System.Text;
using System.Text.Json;
using TerraScale.Dashboard.Pages.Explorer.Models;

namespace TerraScale.Dashboard.Pages.Explorer.ViewModels;

public static class ExplorerImport
{
    public const int MaxDocuments = CollectionClient.MaxBulkInsertDocuments;

    public const int MaxBytes = (2 * 1024 * 1024) - (64 * 1024);

    public const string FieldName = "documents";

    private static readonly JsonDocumentOptions ParseOptions = new() { MaxDepth = 64 };

    public static ImportInput Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new DocumentInputInvalid("Paste a JSON array of objects or NDJSON lines, or choose a .json or .ndjson file.");
        }

        if (Encoding.UTF8.GetByteCount(text) > MaxBytes)
        {
            return new DocumentInputInvalid("Imports are limited to 1.9 MiB so the upload fits the 2 MiB request limit. Split the file and import it in parts.");
        }

        var trimmed = text.AsSpan().TrimStart();
        return trimmed.Length > 0 && trimmed[0] == '[' ? ParseArray(text) : ParseLines(text);
    }

    private static ImportInput ParseArray(string text)
    {
        JsonDocument parsed;
        try
        {
            parsed = JsonDocument.Parse(text, ParseOptions);
        }
        catch (JsonException error)
        {
            return new DocumentInputInvalid($"The JSON array is not valid JSON: {error.Message}");
        }

        using (parsed)
        {
            var root = parsed.RootElement;
            var count = root.GetArrayLength();
            if (count is 0 or > MaxDocuments)
            {
                return TooMany(count);
            }

            var documents = new JsonElement[count];
            var index = 0;
            foreach (var item in root.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    return new DocumentInputInvalid($"Item {Position(index)} must be a JSON object.");
                }

                documents[index++] = item.Clone();
            }

            return new ImportBatch(documents, "JSON array");
        }
    }

    private static ImportInput ParseLines(string text)
    {
        var documents = new List<JsonElement>();
        var lineNumber = 0;
        foreach (var raw in text.Split('\n'))
        {
            lineNumber++;
            var line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (documents.Count == MaxDocuments)
            {
                return TooMany(MaxDocuments + 1);
            }

            JsonDocument parsed;
            try
            {
                parsed = JsonDocument.Parse(line, ParseOptions);
            }
            catch (JsonException error)
            {
                return LineProblem(text, $"Line {Position(lineNumber - 1)} is not valid JSON: {error.Message}");
            }

            using (parsed)
            {
                if (parsed.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return LineProblem(text, $"Line {Position(lineNumber - 1)} must be a JSON object.");
                }

                documents.Add(parsed.RootElement.Clone());
            }
        }

        return documents.Count == 0 ? TooMany(0) : new ImportBatch(documents, "NDJSON");
    }

    private static DocumentInputInvalid LineProblem(string text, string message) =>
        SingleValueKind(text) is { } kind
            ? new DocumentInputInvalid($"An import must be a JSON array of objects or one JSON object per line, but this text is a single JSON {kind}. Put each document in a JSON object, inside [ ] or one per line.")
            : new DocumentInputInvalid(message);

    private static string? SingleValueKind(string text)
    {
        try
        {
            using var parsed = JsonDocument.Parse(text, ParseOptions);
            return parsed.RootElement.ValueKind switch
            {
                JsonValueKind.Object => "object spread over several lines",
                JsonValueKind.String => "string",
                JsonValueKind.Number => "number",
                JsonValueKind.True or JsonValueKind.False => "boolean",
                JsonValueKind.Null => "null",
                _ => null,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static DocumentInputInvalid TooMany(int count) =>
        count == 0
            ? new DocumentInputInvalid("The import contains no documents.")
            : new DocumentInputInvalid($"Imports insert at most {MaxDocuments} documents in one atomic bulk insert; split larger files.");

    private static string Position(int zeroBased) => (zeroBased + 1).ToString(CultureInfo.InvariantCulture);
}
