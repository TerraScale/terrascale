using System.Globalization;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Sdk;

namespace TerraScale.Cli;

internal static class SchemaTypes
{
    internal const string DefaultOut = "schema.ts";

    private const long MaxInputBytes = 16 * 1024 * 1024;

    private static readonly string[] Suffixes = ["Data", "Insert", "Update", "Document"];

    private static readonly HashSet<string> ReservedValues = new(StringComparer.Ordinal)
    {
        "break", "case", "catch", "class", "const", "continue", "debugger", "default", "delete", "do",
        "else", "enum", "export", "extends", "false", "finally", "for", "function", "if", "import",
        "in", "instanceof", "new", "null", "return", "super", "switch", "this", "throw", "true",
        "try", "typeof", "var", "void", "while", "with", "yield", "let", "static", "implements",
        "interface", "package", "private", "protected", "public", "await", "arguments", "eval",
        "undefined", "async", "of", "as", "from", "type", "satisfies", "declare", "module",
        "namespace", "abstract", "readonly", "keyof", "infer", "is", "unique", "never", "unknown",
        "any", "object", "string", "number", "boolean", "symbol", "bigint", "global", "globalThis",
        "defineCollection", "field", "schema",
    };

    private static readonly HashSet<string> ReservedTypes = new(StringComparer.Ordinal)
    {
        "InferCollectionData", "InferInsertInput", "InferStoredDocument", "InferUpdateInput", "SchemaCollectionName",
    };

    internal static async Task<int> RunAsync(string[] args, CancellationToken ct)
    {
        string? file = null;
        string? output = null;
        var force = false;
        var json = false;
        for (var i = 2; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg is "--help" or "-h")
            {
                Console.WriteLine("ts schema types [FILE] [--out schema.ts] [--force] [--json]\n\nWrite a typed TypeScript SDK module from a schema template file.");
                return 0;
            }

            Program.SplitOption(arg, out var flag, out var inlineValue);
            switch (flag)
            {
                case "--force" when inlineValue is null && !force:
                    force = true;
                    break;
                case "--json" when inlineValue is null && !json:
                    json = true;
                    break;
                case "--out" when output is null && inlineValue is { Length: > 0 }:
                    output = inlineValue;
                    break;
                case "--out" when output is null && inlineValue is null && i + 1 < args.Length && args[i + 1].Length > 0 && !args[i + 1].StartsWith('-'):
                    output = args[++i];
                    break;
                case { Length: > 0 } when file is null && inlineValue is null && !arg.StartsWith('-'):
                    file = arg;
                    break;
                default:
                    return Program.Error($"Check argument '{arg}'. Run ts schema help.", args.Contains("--json", StringComparer.Ordinal));
            }
        }

        var input = Path.GetFullPath(file ?? SchemaCommand.DefaultFile);
        var target = Path.GetFullPath(output ?? DefaultOut);
        if (Path.GetExtension(target).ToLowerInvariant() is not (".ts" or ".mts" or ".cts") || target.EndsWith(".d.ts", StringComparison.OrdinalIgnoreCase))
        {
            return Program.Error("Use --out with a .ts, .mts or .cts file such as schema.ts.", json);
        }

        if (string.Equals(input, target, StringComparison.Ordinal))
        {
            return Program.Error("Write the types to a different file than the template.", json);
        }

        if (!File.Exists(input))
        {
            return Program.Error($"{input} does not exist. Run ts schema generate --from DATABASE first.", json);
        }

        if (new FileInfo(input).Length > MaxInputBytes)
        {
            return Program.Error($"{input} is larger than 16 MB.", json);
        }

        if (Directory.Exists(target))
        {
            return Program.Error($"{target} is a directory. Pass a file path with --out.", json);
        }

        if (File.Exists(target) && !force)
        {
            return Program.Error($"{target} already exists. Add --force to replace it.", json);
        }

        SchemaTemplateRequest? template;
        try
        {
            await using var stream = File.OpenRead(input);
            template = await JsonSerializer.DeserializeAsync<SchemaTemplateRequest>(stream, SchemaCommand.FileJson, ct);
        }
        catch (JsonException ex)
        {
            return Program.Error($"{input} is not a valid schema template: {ex.Message}", json);
        }

        if (template is null)
        {
            return Program.Error($"{input} is not a valid schema template.", json);
        }

        if (Validate(template) is { } error)
        {
            return Program.Error($"{input}: {error}", json);
        }

        var text = Emit(template);
        var directory = Path.GetDirectoryName(target);
        if (directory is { Length: > 0 } && !Directory.Exists(directory))
        {
            return Program.Error($"{directory} does not exist.", json);
        }

        var bytes = new UTF8Encoding(false).GetBytes(text);
        try
        {
            if (force)
            {
                var temp = Path.Combine(directory ?? ".", $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.tmp");
                var moved = false;
                try
                {
                    await File.WriteAllBytesAsync(temp, bytes, ct);
                    File.Move(temp, target, overwrite: true);
                    moved = true;
                }
                finally
                {
                    if (!moved)
                    {
                        File.Delete(temp);
                    }
                }
            }
            else
            {
                await using var stream = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true);
                await stream.WriteAsync(bytes, ct);
            }
        }
        catch (IOException) when (!force && File.Exists(target))
        {
            return Program.Error($"{target} already exists. Add --force to replace it.", json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Program.Error($"Could not write {target}: {ex.Message}", json);
        }

        Console.WriteLine(json
            ? JsonSerializer.Serialize(new { file = target, template.Name, template.Version, collections = template.Collections.Count }, SchemaCommand.FileJson)
            : $"Wrote {target}  {template.Name} v{template.Version}  {template.Collections.Count} collection(s)");
        return 0;
    }

    internal static string? Validate(SchemaTemplateRequest template)
    {
        if (!Identifiers.IsValidName(template.Name))
        {
            return "Template name must use lowercase letters, digits and underscores and start with a letter.";
        }

        if (template.Version is < 1 or > 1_000_000)
        {
            return "Template version must be a whole number from 1 to 1000000.";
        }

        if (template.Collections is not { Count: > 0 } collections || collections.Any(static collection => collection is null))
        {
            return "List at least one collection.";
        }

        var byName = new Dictionary<string, CreateCollectionRequest>(StringComparer.Ordinal);
        foreach (var collection in collections)
        {
            if (!Identifiers.IsValidName(collection.Name))
            {
                return $"Collection name '{collection.Name}' must match ^[a-z][a-z0-9_]{{0,62}}$.";
            }

            if (!byName.TryAdd(collection.Name, collection))
            {
                return $"Collection '{collection.Name}' is listed twice.";
            }
        }

        foreach (var collection in collections)
        {
            if (ValidateCollection(collection, byName) is { } error)
            {
                return $"Collection '{collection.Name}': {error}";
            }
        }

        return null;
    }

    private static string? ValidateCollection(CreateCollectionRequest collection, Dictionary<string, CreateCollectionRequest> byName)
    {
        if (!Enum.IsDefined(collection.Mode))
        {
            return "mode must be Schema, Hybrid or Schemaless.";
        }

        var fields = collection.Fields ?? [];
        if (fields.Any(static field => field is null) || (collection.Indexes ?? []).Any(static index => index is null) || (collection.Relations ?? []).Any(static relation => relation is null))
        {
            return "fields, indexes and relations must not contain null entries.";
        }

        if (collection.Mode == CollectionMode.Schemaless && fields.Count > 0)
        {
            return "Schemaless collections cannot declare fields. Use Schema or Hybrid mode.";
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            if (ValidateField(collection, field, byName) is { } error)
            {
                return error;
            }

            if (!seen.Add(field.Name))
            {
                return $"field '{field.Name}' is listed twice.";
            }
        }

        seen.Clear();
        foreach (var index in collection.Indexes ?? [])
        {
            if (!Identifiers.IsValidName(index.Name) || !seen.Add(index.Name))
            {
                return $"index name '{index.Name}' is invalid or listed twice.";
            }

            if (index.Fields is not { Count: > 0 } paths)
            {
                return $"index '{index.Name}' must include at least one field.";
            }

            foreach (var path in paths)
            {
                if (ResolvePath(collection, path) is { } error)
                {
                    return $"index '{index.Name}': {error}";
                }
            }
        }

        seen.Clear();
        foreach (var relation in collection.Relations ?? [])
        {
            if (!Identifiers.IsValidName(relation.Name) || !seen.Add(relation.Name))
            {
                return $"relation name '{relation.Name}' is invalid or listed twice.";
            }

            if (relation.TargetCollection is null || !byName.TryGetValue(relation.TargetCollection, out var target))
            {
                return $"relation '{relation.Name}' targets '{relation.TargetCollection}', which is not in the template.";
            }

            if (ResolvePath(collection, relation.LocalField) is { } local)
            {
                return $"relation '{relation.Name}' localField: {local}";
            }

            if (ResolvePath(target, relation.TargetField) is { } remote)
            {
                return $"relation '{relation.Name}' targetField: {remote}";
            }
        }

        return null;
    }

    private static string? ValidateField(CreateCollectionRequest collection, FieldDefinition field, Dictionary<string, CreateCollectionRequest> byName)
    {
        if (!Identifiers.IsValidName(field.Name))
        {
            return $"field name '{field.Name}' must match ^[a-z][a-z0-9_]{{0,62}}$.";
        }

        if (field.Name is "id" or "_data" or "_extra")
        {
            return $"field name '{field.Name}' is reserved.";
        }

        if (!Enum.IsDefined(field.Type) || !Enum.IsDefined(field.OnDelete))
        {
            return $"field '{field.Name}' has an unknown type or onDelete value.";
        }

        if (field.Type == FieldType.Ref)
        {
            if (field.RefCollection is not { } refCollection || !byName.ContainsKey(refCollection))
            {
                return $"ref field '{field.Name}' must name a refCollection that is in the template.";
            }

            if (field.OnDelete == OnDeleteAction.SetNull && field.Required)
            {
                return $"ref field '{field.Name}' cannot be both required and onDelete SetNull.";
            }
        }
        else if (field.RefCollection is not null)
        {
            return $"field '{field.Name}' sets refCollection but its type is not Ref.";
        }

        if ((field.Min is not null || field.Max is not null) && field.Type is not (FieldType.Whole or FieldType.Real))
        {
            return $"field '{field.Name}' may only set min and max when its type is Whole or Real.";
        }

        if (field.Min is { } min && !double.IsFinite(min) || field.Max is { } max && !double.IsFinite(max) || field.Min > field.Max)
        {
            return $"field '{field.Name}' needs finite min and max with min <= max.";
        }

        if ((field.MinLength is not null || field.MaxLength is not null || field.AllowedValues is not null) && field.Type != FieldType.Text)
        {
            return $"field '{field.Name}' may only set minLength, maxLength and allowedValues when its type is Text.";
        }

        if (field.MinLength is < 0 || field.MaxLength is < 0 || field.MinLength > field.MaxLength)
        {
            return $"field '{field.Name}' needs non-negative minLength and maxLength with minLength <= maxLength.";
        }

        if (field.AllowedValues is { } allowed && (allowed.Count == 0 || allowed.Any(static value => value is null || value.Contains('\0'))))
        {
            return $"field '{field.Name}' allowedValues must be non-empty strings without NUL characters.";
        }

        return field.DefaultValue is { } raw && !IsValidDefault(field, raw)
            ? $"field '{field.Name}' defaultValue does not match type {field.Type}."
            : null;
    }

    private static bool IsValidDefault(FieldDefinition field, string raw) =>
        field.Type switch
        {
            FieldType.Text => !raw.Contains('\0'),
            FieldType.Whole => long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out _),
            FieldType.Real => double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var real) && double.IsFinite(real),
            FieldType.Bool => raw is "1" or "0" || string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase) || string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase),
            FieldType.DateTime => DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _),
            FieldType.Json => IsJson(raw, field.Required),
            FieldType.Ref => Identifiers.IsValidDocumentId(raw),
            _ => false,
        };

    private static bool IsJson(string raw, bool required)
    {
        try
        {
            using var document = JsonDocument.Parse(raw);
            return !(required && document.RootElement.ValueKind == JsonValueKind.Null);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? ResolvePath(CreateCollectionRequest collection, string? path)
    {
        if (!Identifiers.IsValidFieldPath(path))
        {
            return $"field '{path}' is invalid.";
        }

        var dot = path!.IndexOf('.', StringComparison.Ordinal);
        var root = dot >= 0 ? path[..dot] : path;
        if (root is "id" or "createdAt" or "updatedAt")
        {
            return dot >= 0 ? $"field '{root}' does not support nested paths." : null;
        }

        if (collection.Mode == CollectionMode.Schemaless)
        {
            return null;
        }

        if ((collection.Fields ?? []).FirstOrDefault(field => field.Name == root) is { } declared)
        {
            return dot >= 0 && declared.Type != FieldType.Json ? $"field '{root}' of type {declared.Type} does not support nested paths." : null;
        }

        return collection.Mode == CollectionMode.Schema ? $"unknown field '{root}'." : null;
    }

    internal static string Emit(SchemaTemplateRequest template)
    {
        var collections = template.Collections.OrderBy(static collection => collection.Name, StringComparer.Ordinal).ToArray();
        var names = AssignNames(collections);
        var text = new StringBuilder();
        text.Append("import {\n  defineCollection,\n");
        if (collections.Any(static collection => collection.Fields is { Count: > 0 }))
        {
            text.Append("  field,\n");
        }
        text.Append("  type InferCollectionData,\n  type InferInsertInput,\n  type InferStoredDocument,\n  type InferUpdateInput,\n} from '@terrascale/sdk'\n");
        foreach (var collection in collections)
        {
            var name = names[collection.Name];
            text.Append('\n').Append("export const ").Append(name).Append(" = defineCollection({\n");
            text.Append("  name: ").Append(Quote(collection.Name)).Append(",\n");
            text.Append("  mode: ").Append(Quote(Mode(collection.Mode))).Append(",\n");
            if (collection.Fields is { Count: > 0 } fields)
            {
                text.Append("  fields: {\n");
                foreach (var field in fields)
                {
                    text.Append("    ").Append(field.Name).Append(": ").Append(Field(field)).Append(",\n");
                }

                text.Append("  },\n");
            }

            if (collection.Indexes is { Count: > 0 } indexes)
            {
                text.Append("  indexes: [\n");
                foreach (var index in indexes)
                {
                    text.Append("    { name: ").Append(Quote(index.Name)).Append(", fields: [")
                        .AppendJoin(", ", index.Fields.Select(Quote)).Append(']');
                    if (index.Unique)
                    {
                        text.Append(", unique: true");
                    }

                    text.Append(" },\n");
                }

                text.Append("  ],\n");
            }

            if (collection.Relations is { Count: > 0 } relations)
            {
                text.Append("  relations: {\n");
                foreach (var relation in relations)
                {
                    text.Append("    ").Append(relation.Name).Append(": { targetCollection: ").Append(Quote(relation.TargetCollection))
                        .Append(", localField: ").Append(Quote(relation.LocalField));
                    if (relation.TargetField != "id")
                    {
                        text.Append(", targetField: ").Append(Quote(relation.TargetField));
                    }

                    if (relation.Many)
                    {
                        text.Append(", many: true");
                    }

                    text.Append(" },\n");
                }

                text.Append("  },\n");
            }

            text.Append("})\n\n");
            var type = Pascal(name);
            text.Append("export type ").Append(type).Append("Data = InferCollectionData<typeof ").Append(name).Append(">\n");
            text.Append("export type ").Append(type).Append("Insert = InferInsertInput<typeof ").Append(name).Append(">\n");
            text.Append("export type ").Append(type).Append("Update = InferUpdateInput<typeof ").Append(name).Append(">\n");
            text.Append("export type ").Append(type).Append("Document = InferStoredDocument<typeof ").Append(name).Append(">\n");
        }

        text.Append("\nexport const schema = {\n  name: ").Append(Quote(template.Name)).Append(",\n  version: ")
            .Append(template.Version.ToString(CultureInfo.InvariantCulture)).Append(",\n  collections: {\n");
        foreach (var collection in collections)
        {
            var name = names[collection.Name];
            text.Append("    ").Append(collection.Name == name ? name : $"{collection.Name}: {name}").Append(",\n");
        }

        text.Append("  },\n} as const\n\nexport type SchemaCollectionName = keyof typeof schema.collections\n");
        return text.ToString();
    }

    private static Dictionary<string, string> AssignNames(IReadOnlyList<CreateCollectionRequest> collections)
    {
        var taken = new HashSet<string>(StringComparer.Ordinal);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var collection in collections)
        {
            var camel = Camel(collection.Name);
            string[] candidates = [camel, collection.Name, camel + "Collection"];
            var chosen = candidates.FirstOrDefault(candidate => IsFree(candidate, taken));
            for (var n = 2; chosen is null; n++)
            {
                var candidate = string.Create(CultureInfo.InvariantCulture, $"{camel}Collection{n}");
                chosen = IsFree(candidate, taken) ? candidate : null;
            }

            taken.Add(chosen);
            names[collection.Name] = chosen;
        }

        return names;
    }

    private static bool IsFree(string candidate, HashSet<string> taken) =>
        !taken.Contains(candidate)
        && !ReservedValues.Contains(candidate)
        && !Suffixes.Any(suffix => ReservedTypes.Contains(Pascal(candidate) + suffix));

    private static string Camel(string name)
    {
        var parts = name.Split('_', StringSplitOptions.RemoveEmptyEntries);
        var text = new StringBuilder(parts[0]);
        foreach (var part in parts.Skip(1))
        {
            text.Append(char.ToUpperInvariant(part[0])).Append(part, 1, part.Length - 1);
        }

        return text.ToString();
    }

    private static string Pascal(string name) => char.ToUpperInvariant(name[0]) + name[1..];

    private static string Mode(CollectionMode mode) =>
        mode switch
        {
            CollectionMode.Schema => "schema",
            CollectionMode.Hybrid => "hybrid",
            _ => "schemaless",
        };

    private static string Field(FieldDefinition field)
    {
        var options = new List<string>();
        if (field.Required)
        {
            options.Add("required: true");
        }

        if (field.Unique)
        {
            options.Add("unique: true");
        }

        if (field.Type == FieldType.Ref && field.OnDelete != OnDeleteAction.Restrict)
        {
            options.Add($"onDelete: {Quote(field.OnDelete == OnDeleteAction.Cascade ? "cascade" : "setNull")}");
        }

        if (field.DefaultValue is { } value)
        {
            options.Add($"defaultValue: {Quote(value)}");
        }

        if (field.Searchable)
        {
            options.Add("searchable: true");
        }

        if (field.Min is { } min)
        {
            options.Add($"min: {Number(min)}");
        }

        if (field.Max is { } max)
        {
            options.Add($"max: {Number(max)}");
        }

        if (field.MinLength is { } minLength)
        {
            options.Add($"minLength: {minLength.ToString(CultureInfo.InvariantCulture)}");
        }

        if (field.MaxLength is { } maxLength)
        {
            options.Add($"maxLength: {maxLength.ToString(CultureInfo.InvariantCulture)}");
        }

        if (field.AllowedValues is { } allowed)
        {
            options.Add($"allowedValues: [{string.Join(", ", allowed.Select(Quote))}]");
        }

        var body = options.Count == 0 ? "" : $"{{ {string.Join(", ", options)} }}";
        return field.Type switch
        {
            FieldType.Ref => $"field.ref({Quote(field.RefCollection!)}{(body.Length == 0 ? "" : ", " + body)})",
            FieldType.Text => $"field.text({body})",
            FieldType.Whole => $"field.whole({body})",
            FieldType.Real => $"field.real({body})",
            FieldType.Bool => $"field.bool({body})",
            FieldType.DateTime => $"field.datetime({body})",
            _ => $"field.json({body})",
        };
    }

    private static string Number(double value) =>
        value == 0 ? "0" : value.ToString("R", CultureInfo.InvariantCulture);

    private static string Quote(string value)
    {
        var text = new StringBuilder(value.Length + 2).Append('\'');
        foreach (var c in value)
        {
            switch (c)
            {
                case '\\':
                    text.Append(@"\\");
                    break;
                case '\'':
                    text.Append(@"\'");
                    break;
                case >= ' ' and <= '~':
                    text.Append(c);
                    break;
                default:
                    text.Append(@"\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    break;
            }
        }

        return text.Append('\'').ToString();
    }
}
