using System.Text.Json;
using System.Text.Json.Serialization;
using TerraScale.Engine.Query;

namespace TerraScale.Engine.Schema;

internal sealed class DefaultValueJsonConverter : JsonConverter<string?>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            return reader.GetString();
        }

        if (reader.TokenType == JsonTokenType.True)
        {
            return "true";
        }

        if (reader.TokenType == JsonTokenType.False)
        {
            return "false";
        }

        using var document = JsonDocument.ParseValue(ref reader);
        return document.RootElement.GetRawText();
    }

    public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
        }
        else
        {
            writer.WriteStringValue(value);
        }
    }
}

[JsonConverter(typeof(StrictEnumConverter<CollectionMode>))]
public enum CollectionMode
{
    Schemaless,
    Schema,
    Hybrid,
}

[JsonConverter(typeof(StrictEnumConverter<FieldType>))]
public enum FieldType
{
    Text,
    Whole,
    Real,
    Bool,
    DateTime,
    Json,
    Ref,
}

[JsonConverter(typeof(StrictEnumConverter<OnDeleteAction>))]
public enum OnDeleteAction
{
    Restrict,
    Cascade,
    SetNull,
}

public sealed record FieldDefinition(
    string Name,
    FieldType Type,
    bool Required = false,
    bool Unique = false,
    string? RefCollection = null,
    OnDeleteAction OnDelete = OnDeleteAction.Restrict,
    [property: JsonConverter(typeof(DefaultValueJsonConverter))] string? DefaultValue = null,
    bool Searchable = false,
    double? Min = null,
    double? Max = null,
    int? MinLength = null,
    int? MaxLength = null,
    IReadOnlyList<string>? AllowedValues = null);

public sealed record RelationDefinition(
    string Name,
    string TargetCollection,
    string LocalField,
    string TargetField = "id",
    bool Many = false);

public sealed record IndexDefinition(
    string Name,
    IReadOnlyList<string> Fields,
    bool Unique = false);

public sealed record CollectionDefinition(
    string Name,
    CollectionMode Mode,
    IReadOnlyList<FieldDefinition> Fields,
    IReadOnlyList<IndexDefinition> Indexes,
    IReadOnlyList<RelationDefinition> Relations,
    string? Description = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? SearchUndeclared = null);

public sealed record CreateCollectionRequest(
    string Name,
    CollectionMode Mode = CollectionMode.Schemaless,
    IReadOnlyList<FieldDefinition>? Fields = null,
    IReadOnlyList<IndexDefinition>? Indexes = null,
    IReadOnlyList<RelationDefinition>? Relations = null,
    string? Description = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? SearchUndeclared = null);

public sealed record SetCollectionDescriptionRequest(string Description, string? ExpectedDescription = null);

public sealed record AddFieldRequest(FieldDefinition Field);

public sealed record AddRelationRequest(RelationDefinition Relation);

public sealed record CreateIndexRequest(
    string Name,
    IReadOnlyList<string> Fields,
    bool Unique = false);
