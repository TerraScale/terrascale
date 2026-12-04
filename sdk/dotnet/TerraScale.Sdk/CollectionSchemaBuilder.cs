namespace TerraScale.Sdk;

public sealed class CollectionSchemaBuilder
{
    private readonly List<FieldDefinition> _fields = [];
    private readonly List<IndexDefinition> _indexes = [];
    private readonly List<RelationDefinition> _relations = [];
    private CollectionMode _mode = CollectionMode.Schemaless;

    public CollectionSchemaBuilder Schemaless()
    {
        _mode = CollectionMode.Schemaless;
        return this;
    }

    public CollectionSchemaBuilder StrictSchema()
    {
        _mode = CollectionMode.Schema;
        return this;
    }

    public CollectionSchemaBuilder Hybrid()
    {
        _mode = CollectionMode.Hybrid;
        return this;
    }

    public CollectionSchemaBuilder Field(FieldDefinition field)
    {
        ArgumentNullException.ThrowIfNull(field);
        ArgumentException.ThrowIfNullOrEmpty(field.Name);
        _fields.Add(field);
        return this;
    }

    public CollectionSchemaBuilder Text(
        string name,
        bool required = false,
        bool unique = false,
        bool searchable = false,
        string? defaultValue = null) =>
        Field(new FieldDefinition(name, FieldType.Text, required, unique, DefaultValue: defaultValue, Searchable: searchable));

    public CollectionSchemaBuilder Whole(string name, bool required = false, bool unique = false, string? defaultValue = null) =>
        Field(new FieldDefinition(name, FieldType.Whole, required, unique, DefaultValue: defaultValue));

    public CollectionSchemaBuilder Real(string name, bool required = false, bool unique = false, string? defaultValue = null) =>
        Field(new FieldDefinition(name, FieldType.Real, required, unique, DefaultValue: defaultValue));

    public CollectionSchemaBuilder Bool(string name, bool required = false, string? defaultValue = null) =>
        Field(new FieldDefinition(name, FieldType.Bool, required, DefaultValue: defaultValue));

    public CollectionSchemaBuilder DateTime(string name, bool required = false, bool unique = false, string? defaultValue = null) =>
        Field(new FieldDefinition(name, FieldType.DateTime, required, unique, DefaultValue: defaultValue));

    public CollectionSchemaBuilder Json(string name, bool required = false, bool searchable = false) =>
        Field(new FieldDefinition(name, FieldType.Json, required, Searchable: searchable));

    public CollectionSchemaBuilder Ref(
        string name,
        string refCollection,
        OnDeleteAction onDelete = OnDeleteAction.Restrict,
        bool required = false,
        bool unique = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(refCollection);
        return Field(new FieldDefinition(name, FieldType.Ref, required, unique, refCollection, onDelete));
    }

    public CollectionSchemaBuilder Index(string name, params ReadOnlySpan<string> fields) => AddIndex(name, unique: false, fields);

    public CollectionSchemaBuilder UniqueIndex(string name, params ReadOnlySpan<string> fields) => AddIndex(name, unique: true, fields);

    public CollectionSchemaBuilder Relation(
        string name,
        string targetCollection,
        string localField,
        string targetField = "id",
        bool many = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(targetCollection);
        ArgumentException.ThrowIfNullOrEmpty(localField);
        ArgumentException.ThrowIfNullOrEmpty(targetField);
        _relations.Add(new RelationDefinition(name, targetCollection, localField, targetField, many));
        return this;
    }

    public CreateCollectionRequest Build(string collectionName)
    {
        ArgumentException.ThrowIfNullOrEmpty(collectionName);
        return new CreateCollectionRequest(
            collectionName,
            _mode,
            _fields.Count > 0 ? [.. _fields] : null,
            _indexes.Count > 0 ? [.. _indexes] : null,
            _relations.Count > 0 ? [.. _relations] : null);
    }

    private CollectionSchemaBuilder AddIndex(string name, bool unique, ReadOnlySpan<string> fields)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentOutOfRangeException.ThrowIfZero(fields.Length);
        foreach (var field in fields)
        {
            ArgumentException.ThrowIfNullOrEmpty(field);
        }
        _indexes.Add(new IndexDefinition(name, [.. fields], unique));
        return this;
    }
}
