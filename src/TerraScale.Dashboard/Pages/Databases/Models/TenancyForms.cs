using System.Globalization;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.Models;

public readonly record struct TemplatePin(string? Template, int? Version);

public readonly union TenantFieldsParse(IReadOnlyList<TenantFieldDefinition>, DatabaseValidationFailed);

public readonly union TenantDatabasesParse(IReadOnlyList<TenantDatabaseSpec>, DatabaseValidationFailed);

public readonly union TemplatePinParse(TemplatePin, DatabaseValidationFailed);

public static class TenancyForms
{
    public const string DefaultEnvironment = "production";
    public const string DefaultService = "app";
    public const int MaxKeyLength = 32;
    public const int MaxLabelLength = 64;

    public static IReadOnlyList<string> FieldTypes { get; } = ["text", "number", "integer", "boolean", "date", "datetime", "email", "url"];

    public static bool IsKey(string value) =>
        value is { Length: > 0 and <= MaxKeyLength } && SchemaForms.IsName(value);

    public static string FieldsText(IReadOnlyList<TenantFieldDefinition>? fields) =>
        string.Join('\n', (fields ?? []).Select(static field => field.Required ? $"{field.Name} {field.Type} required" : $"{field.Name} {field.Type}"));

    public static string DatabasesText(IReadOnlyList<TenantDatabaseSpec>? databases) =>
        string.Join('\n', (databases ?? []).Select(SpecText));

    public static string SpecText(TenantDatabaseSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var parts = new List<string> { spec.Name };
        if (!string.Equals(spec.Environment, DefaultEnvironment, StringComparison.Ordinal))
        {
            parts.Add($"env={spec.Environment}");
        }

        if (!string.Equals(spec.Service, DefaultService, StringComparison.Ordinal))
        {
            parts.Add($"service={spec.Service}");
        }

        if (spec.Template is { Length: > 0 } template)
        {
            parts.Add(spec.Version is { } version ? $"schema={template}@{version}" : $"schema={template}");
        }

        if (spec.Regions is { Count: > 0 } regions)
        {
            parts.Add($"regions={string.Join(',', regions)}");
        }

        if (spec.Consistency is { Length: > 0 } consistency)
        {
            parts.Add($"consistency={consistency}");
        }

        return string.Join(' ', parts);
    }

    public static TenantFieldsParse ParseFields(string raw)
    {
        var fields = new List<TenantFieldDefinition>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in Lines(raw))
        {
            var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (tokens.Length is < 1 or > 3)
            {
                return new DatabaseValidationFailed($"'{line}' should read: name type [required].");
            }

            var name = tokens[0].ToLowerInvariant();
            if (!IsKey(name) || !names.Add(name))
            {
                return new DatabaseValidationFailed($"Field '{tokens[0]}' needs a unique lowercase name (a-z, 0-9, _).");
            }

            var type = tokens.Length > 1 ? tokens[1].ToLowerInvariant() : "text";
            if (!FieldTypes.Contains(type, StringComparer.Ordinal))
            {
                return new DatabaseValidationFailed($"Field '{name}' uses an unknown type '{tokens[1]}'. Use {string.Join(", ", FieldTypes)}.");
            }

            if (tokens.Length == 3 && !string.Equals(tokens[2], "required", StringComparison.OrdinalIgnoreCase))
            {
                return new DatabaseValidationFailed($"Field '{name}' ends with '{tokens[2]}'. Only 'required' may follow the type.");
            }

            fields.Add(new TenantFieldDefinition(name, type, tokens.Length == 3));
        }

        return fields.Count > TenancyState.MaxFields
            ? new DatabaseValidationFailed($"A tenant type holds up to {TenancyState.MaxFields} fields.")
            : fields;
    }

    public static TenantDatabasesParse ParseDatabases(string raw)
    {
        var specs = new List<TenantDatabaseSpec>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in Lines(raw))
        {
            var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var name = tokens[0].ToLowerInvariant();
            if (!SchemaForms.IsName(name))
            {
                return new DatabaseValidationFailed($"Database '{tokens[0]}' must start with a lowercase letter and use a-z, 0-9 or _.");
            }

            var spec = new TenantDatabaseSpec(name);
            foreach (var token in tokens.Skip(1))
            {
                var equals = token.IndexOf('=', StringComparison.Ordinal);
                if (equals <= 0)
                {
                    return new DatabaseValidationFailed($"'{token}' in '{line}' should read key=value (env, service, schema, regions or consistency).");
                }

                var key = token[..equals].ToLowerInvariant();
                var value = token[(equals + 1)..].Trim();
                var next = ApplyToken(spec, key, value);
                if (next is null)
                {
                    return new DatabaseValidationFailed($"'{token}' in '{line}' is not valid. Use env=, service=, schema=name@version, regions=gru,fra or consistency=regional.");
                }

                spec = next;
            }

            if (!seen.Add($"{spec.Environment}/{spec.Service}/{spec.Name}"))
            {
                return new DatabaseValidationFailed($"'{spec.Name}' appears twice for {spec.Environment} · {spec.Service}.");
            }

            specs.Add(spec);
        }

        return specs.Count > TenancyState.MaxDefaultDatabases
            ? new DatabaseValidationFailed($"A tenant type provisions up to {TenancyState.MaxDefaultDatabases} default databases.")
            : specs;
    }

    public static TemplatePinParse ParsePin(string raw)
    {
        var trimmed = raw?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            return new TemplatePin(null, null);
        }

        var at = trimmed.LastIndexOf('@');
        var name = (at > 0 ? trimmed[..at] : trimmed).ToLowerInvariant();
        if (!SchemaForms.IsName(name))
        {
            return new DatabaseValidationFailed($"Schema '{name}' is not a valid template name.");
        }

        if (at <= 0)
        {
            return new TemplatePin(name, null);
        }

        return int.TryParse(trimmed[(at + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var version) && version > 0
            ? new TemplatePin(name, version)
            : new DatabaseValidationFailed($"Schema version '{trimmed[(at + 1)..]}' must be a positive whole number.");
    }

    public static string PinValue(SchemaTemplateInfo template)
    {
        ArgumentNullException.ThrowIfNull(template);
        return $"{template.Name}@{template.Version.ToString(CultureInfo.InvariantCulture)}";
    }

    private static TenantDatabaseSpec? ApplyToken(TenantDatabaseSpec spec, string key, string value) => key switch
    {
        "env" or "environment" when IsKey(value.ToLowerInvariant()) => spec with { Environment = value.ToLowerInvariant() },
        "service" when IsKey(value.ToLowerInvariant()) => spec with { Service = value.ToLowerInvariant() },
        "schema" or "template" => ParsePin(value) switch
        {
            TemplatePin { Template: { Length: > 0 } template } pin => spec with { Template = template, Version = pin.Version },
            TemplatePin => null,
            DatabaseValidationFailed => null,
        },
        "consistency" when value.ToLowerInvariant() is "eventual" or "regional" => spec with { Consistency = value.ToLowerInvariant() },
        "regions" => Regions(value) is { Count: > 0 } regions ? spec with { Regions = regions } : null,
        _ => null,
    };

    private static IReadOnlyList<string> Regions(string value) =>
    [
        .. value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static region => region.ToLowerInvariant())
            .Where(static region => region.Length is > 0 and <= 16 && region.All(char.IsAsciiLetterOrDigit))
            .Distinct(StringComparer.Ordinal),
    ];

    private static IEnumerable<string> Lines(string raw) =>
        (raw ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(static line => line.Length > 0 && !line.StartsWith('#'));
}
