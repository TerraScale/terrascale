using System.Text.Json.Serialization;

namespace TerraScale;

[JsonConverter(typeof(JsonStringEnumConverter<CollectionMode>))]
public enum CollectionMode
{
    Schemaless,
    Schema,
    Hybrid,
}

[JsonConverter(typeof(JsonStringEnumConverter<FieldType>))]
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

[JsonConverter(typeof(JsonStringEnumConverter<OnDeleteAction>))]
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
    string? DefaultValue = null,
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
    IReadOnlyList<RelationDefinition> Relations)
{
    public string? Description { get; init; }
    public bool? SearchUndeclared { get; init; }
}

public sealed record CreateCollectionRequest(
    string Name,
    CollectionMode Mode = CollectionMode.Schemaless,
    IReadOnlyList<FieldDefinition>? Fields = null,
    IReadOnlyList<IndexDefinition>? Indexes = null,
    IReadOnlyList<RelationDefinition>? Relations = null)
{
    public string? Description { get; init; }
    public bool? SearchUndeclared { get; init; }
}

public sealed record CreateCollectionsRequest(IReadOnlyList<CreateCollectionRequest> Collections, bool SkipExisting = false);

public sealed record CreatedCollections(IReadOnlyList<CollectionDefinition> Created, IReadOnlyList<CollectionDefinition> Existing);

public sealed record SetCollectionDescriptionRequest(string Description, string? ExpectedDescription = null);

public sealed record AddFieldRequest(FieldDefinition Field);

public sealed record AddRelationRequest(RelationDefinition Relation);

public sealed record CreateIndexRequest(
    string Name,
    IReadOnlyList<string> Fields,
    bool Unique = false);
