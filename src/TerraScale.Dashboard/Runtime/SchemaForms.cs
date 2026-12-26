using System.Globalization;
using System.Text.Json;

namespace TerraScale.Dashboard.Runtime;

public readonly record struct SchemaInputInvalid(string Message);

public readonly union FieldInput(FieldDefinition, SchemaInputInvalid);

public readonly union FieldsInput(IReadOnlyList<FieldDefinition>, SchemaInputInvalid);

public readonly union CollectionInput(CollectionSchemaBuilder, SchemaInputInvalid);

public static class SchemaForms
{
    private const int MaxFields = 128;

    public static bool IsName(string value) =>
        value.Length is > 0 and <= 63
        && value[0] is >= 'a' and <= 'z'
        && value.All(static c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_');

    public static CollectionInput Collection(DashboardForm form)
    {
        ArgumentNullException.ThrowIfNull(form);
        if (!Enum.TryParse<CollectionMode>(form["mode"], ignoreCase: true, out var mode) || !Enum.IsDefined(mode))
        {
            return new SchemaInputInvalid("Choose Schema, Hybrid or Schemaless mode.");
        }

        var builder = new CollectionSchemaBuilder().Mode(mode).Description(form["description"]);
        var searchableText = Flag(form, "searchableText");
        var fields = Fields(form.Raw("fields"));
        return fields switch
        {
            IReadOnlyList<FieldDefinition> parsed => Apply(builder, parsed, searchableText, mode),
            SchemaInputInvalid invalid => invalid,
        };
    }

    public static FieldsInput Fields(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return (IReadOnlyList<FieldDefinition>)[];
        }

        List<FieldDefinition>? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<List<FieldDefinition>>(json, SdkJson.Options);
        }
        catch (JsonException)
        {
            return new SchemaInputInvalid("Fields JSON is invalid.");
        }

        if (parsed is null || parsed.Count > MaxFields)
        {
            return new SchemaInputInvalid($"Fields JSON must be an array of at most {MaxFields} field objects.");
        }

        foreach (var field in parsed)
        {
            if (field is null || !IsFieldName(field.Name))
            {
                return new SchemaInputInvalid("Use lowercase field names such as full_name. The name id is reserved.");
            }

            if (!Enum.IsDefined(field.Type) || !Enum.IsDefined(field.OnDelete))
            {
                return new SchemaInputInvalid($"Check the type and onDelete action for field '{field.Name}'.");
            }

            if (field.Type == FieldType.Ref && field.RefCollection is not { Length: > 0 })
            {
                return new SchemaInputInvalid($"Ref field '{field.Name}' needs refCollection.");
            }
        }

        return (IReadOnlyList<FieldDefinition>)parsed;
    }

    public static FieldInput Field(DashboardForm form)
    {
        ArgumentNullException.ThrowIfNull(form);
        var name = form["name"];
        if (!IsFieldName(name))
        {
            return new SchemaInputInvalid("Use a lowercase field name such as status. The name id is reserved.");
        }

        if (!Enum.TryParse<FieldType>(form["type"], ignoreCase: true, out var type) || !Enum.IsDefined(type))
        {
            return new SchemaInputInvalid("Choose a field type.");
        }

        var numeric = type is FieldType.Whole or FieldType.Real;
        double? min = null;
        double? max = null;
        if (numeric && (!TryReal(form["min"], out min) || !TryReal(form["max"], out max)))
        {
            return new SchemaInputInvalid("Min and max must be numbers.");
        }

        var text = type == FieldType.Text;
        int? minLength = null;
        int? maxLength = null;
        if (text && (!TryLength(form["minLength"], out minLength) || !TryLength(form["maxLength"], out maxLength)))
        {
            return new SchemaInputInvalid("Min and max length must be whole numbers of zero or more.");
        }

        var refCollection = form["refCollection"];
        if (type == FieldType.Ref && !IsName(refCollection))
        {
            return new SchemaInputInvalid("Ref fields need the target collection name.");
        }

        var onDelete = Enum.TryParse<OnDeleteAction>(form["onDelete"], ignoreCase: true, out var parsedOnDelete) && Enum.IsDefined(parsedOnDelete)
            ? parsedOnDelete
            : OnDeleteAction.Restrict;
        var allowed = text ? form["allowedValues"].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
        var defaultValue = type == FieldType.Ref ? string.Empty
            : text ? form.Raw("defaultValue")
            : form["defaultValue"];
        var required = Flag(form, "required");
        if (required && type == FieldType.Ref)
        {
            return new SchemaInputInvalid("Reference fields added to an existing collection must be optional.");
        }

        if (required && defaultValue.Length == 0)
        {
            return new SchemaInputInvalid("Provide a default value for a required field on an existing collection.");
        }

        return CollectionSchemaBuilder.DefineField(name, type, field =>
        {
            var configured = field
                .Required(required)
                .Unique(Flag(form, "unique"))
                .Searchable(Flag(form, "searchable"))
                .Range(min, max)
                .Length(minLength, maxLength)
                .AllowedValues(allowed)
                .DefaultValue(defaultValue.Length > 0 ? defaultValue : null);
            return type == FieldType.Ref ? configured.RefCollection(refCollection, onDelete) : configured;
        });
    }

    public static IReadOnlyList<string> List(string value) =>
        value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static bool Flag(DashboardForm form, string name)
    {
        ArgumentNullException.ThrowIfNull(form);
        var value = form[name];
        return string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) || string.Equals(value, "on", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsFieldName(string? value) => value is not null and not "id" && IsName(value);

    private static CollectionInput Apply(CollectionSchemaBuilder builder, IReadOnlyList<FieldDefinition> fields, bool searchableText, CollectionMode mode)
    {
        if (mode == CollectionMode.Schemaless && fields.Count > 0)
        {
            return new SchemaInputInvalid("Choose Schema or Hybrid to declare fields, or clear the fields JSON for Schemaless mode.");
        }

        if (mode == CollectionMode.Schema && fields.Count == 0)
        {
            return new SchemaInputInvalid("Schema-full collections need at least one field in the fields JSON.");
        }

        foreach (var field in fields)
        {
            builder.Field(searchableText && field.Type == FieldType.Text ? field with { Searchable = true } : field);
        }

        return builder;
    }

    private static bool TryReal(string text, out double? value)
    {
        value = null;
        if (text.Length == 0)
        {
            return true;
        }

        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed))
        {
            value = parsed;
            return true;
        }

        return false;
    }

    private static bool TryLength(string text, out int? value)
    {
        value = null;
        if (text.Length == 0)
        {
            return true;
        }

        if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
        {
            value = parsed;
            return true;
        }

        return false;
    }
}
