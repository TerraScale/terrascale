using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using TerraScale.Dashboard.Pages.Explorer.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Explorer.ViewModels;

public static class ExplorerSamples
{
    private const int MaxDocumentChars = 256 * 1024;

    public const int MaxPreviewChars = 2048;

    private static readonly JsonSerializerOptions CompactJson = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static (string Text, bool Complete) Preview(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        return json.Length <= MaxPreviewChars ? (json, true) : (json[..MaxPreviewChars], false);
    }

    public static string For(CollectionDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var sample = new JsonObject();
        foreach (var field in definition.Fields)
        {
            sample[field.Name] = SampleValue(field);
        }

        if (definition.Mode != CollectionMode.Schema)
        {
            sample["note"] = definition.Mode == CollectionMode.Hybrid ? "extra fields are kept in hybrid mode" : "any JSON shape works here";
        }

        if (definition.Mode == CollectionMode.Schemaless && definition.Fields.Count == 0)
        {
            sample["type"] = "page.view";
            sample["context"] = new JsonObject { ["path"] = "/pricing", ["referrer"] = "newsletter" };
        }

        return sample.ToJsonString(WorkspaceJson.Pretty);
    }

    public static string Hint(CollectionDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return definition.Mode == CollectionMode.Schema
            ? "Schema-full: only declared fields are accepted and every constraint is enforced."
            : definition.Mode == CollectionMode.Hybrid
                ? "Hybrid: declared fields are validated, extra fields are stored as-is."
                : "Schemaless: any JSON object is accepted.";
    }

    public static DocumentInput Parse(string text, bool preserveId = false)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new DocumentInputInvalid("Enter a JSON object.");
        }

        if (text.Length > MaxDocumentChars)
        {
            return new DocumentInputInvalid("Documents edited in the console must be under 256 KB.");
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false });
        }
        catch (JsonException ex)
        {
            return new DocumentInputInvalid(FormatJsonError("The JSON body is invalid", ex));
        }

        if (node is not JsonObject document)
        {
            return new DocumentInputInvalid("The JSON body must be an object such as {\"name\": \"value\"}.");
        }

        foreach (var system in ExplorerRoutes.System)
        {
            if (!preserveId || system != "id")
            {
                document.Remove(system);
            }
        }

        return document;
    }

    public static string Editable(StoredDocument document, IReadOnlyList<string> include)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(include);
        var values = document.Data
            .Where(pair => !include.Contains(pair.Key, StringComparer.Ordinal) && !ExplorerRoutes.System.Contains(pair.Key, StringComparer.Ordinal))
            .ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal);
        return WorkspaceJson.Format(values);
    }

    public static string Compact(StoredDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var values = document.Data
            .Where(static pair => !ExplorerRoutes.System.Contains(pair.Key, StringComparer.Ordinal))
            .ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal);
        return JsonSerializer.Serialize(values, CompactJson);
    }

    public static JsonObject EditableObject(StoredDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var editable = new JsonObject();
        foreach (var (key, value) in document.Data)
        {
            if (!ExplorerRoutes.System.Contains(key, StringComparer.Ordinal))
            {
                editable[key] = JsonNode.Parse(value.GetRawText());
            }
        }

        return editable;
    }

    public static IReadOnlyList<(string Name, string Json, int Count)> Included(StoredDocument document, IReadOnlyList<string> include)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(include);
        var included = new List<(string, string, int)>();
        foreach (var name in include)
        {
            if (document.Data.TryGetValue(name, out var value))
            {
                var count = value.ValueKind == JsonValueKind.Array ? value.GetArrayLength() : value.ValueKind == JsonValueKind.Null ? 0 : 1;
                included.Add((name, WorkspaceJson.Format(value), count));
            }
        }

        return included;
    }

    private static string FormatJsonError(string prefix, JsonException ex) =>
        ex.LineNumber is { } line && ex.BytePositionInLine is { } column
            ? string.Create(CultureInfo.InvariantCulture, $"{prefix} (line {line + 1}, column {column + 1}).")
            : $"{prefix}.";

    private static JsonNode? SampleValue(FieldDefinition field)
    {
        if (field.AllowedValues is { Count: > 0 } allowed)
        {
            return allowed[0];
        }

        var type = field.Type;
        return type == FieldType.Text ? (field.Name.Contains("email", StringComparison.Ordinal) ? $"{Guid.NewGuid():N}"[..8] + "@example.com" : $"sample {field.Name}")
            : type == FieldType.Whole ? WholeSample(field)
            : type == FieldType.Real ? RealSample(field)
            : type == FieldType.Bool ? true
            : type == FieldType.DateTime ? DateTimeOffset.UnixEpoch.AddYears(56).ToString("O", CultureInfo.InvariantCulture)
            : type == FieldType.Json ? new JsonObject { ["key"] = "value" }
            : $"<{field.RefCollection ?? "target"} document id>";
    }

    private static long WholeSample(FieldDefinition field)
    {
        var value = Math.Max(field.Min ?? 1d, 1d);
        if (field.Max is { } max && value > max)
        {
            value = max;
        }

        return (long)value;
    }

    private static double RealSample(FieldDefinition field)
    {
        var value = Math.Max(field.Min ?? 9.99d, 9.99d);
        return field.Max is { } max && value > max ? max : value;
    }
}
