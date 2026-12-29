namespace TerraScale;

public sealed class FieldBuilder
{
    private readonly string _name;
    private readonly FieldType _type;
    private bool _required;
    private bool _unique;
    private bool _searchable;
    private string? _refCollection;
    private OnDeleteAction _onDelete = OnDeleteAction.Restrict;
    private string? _defaultValue;
    private double? _min;
    private double? _max;
    private int? _minLength;
    private int? _maxLength;
    private IReadOnlyList<string>? _allowedValues;

    internal FieldBuilder(string name, FieldType type)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        _name = name;
        _type = type;
    }

    public FieldBuilder Required(bool required = true)
    {
        _required = required;
        return this;
    }

    public FieldBuilder Unique(bool unique = true)
    {
        _unique = unique;
        return this;
    }

    public FieldBuilder Searchable(bool searchable = true)
    {
        _searchable = searchable;
        return this;
    }

    public FieldBuilder DefaultValue(string? value)
    {
        _defaultValue = value;
        return this;
    }

    public FieldBuilder Min(double? min)
    {
        _min = min;
        return this;
    }

    public FieldBuilder Max(double? max)
    {
        _max = max;
        return this;
    }

    public FieldBuilder Range(double? min, double? max) => Min(min).Max(max);

    public FieldBuilder MinLength(int? minLength)
    {
        if (minLength is { } value)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
        }
        _minLength = minLength;
        return this;
    }

    public FieldBuilder MaxLength(int? maxLength)
    {
        if (maxLength is { } value)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
        }
        _maxLength = maxLength;
        return this;
    }

    public FieldBuilder Length(int? minLength, int? maxLength) => MinLength(minLength).MaxLength(maxLength);

    public FieldBuilder AllowedValues(params IEnumerable<string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var list = values.ToArray();
        _allowedValues = list.Length > 0 ? list : null;
        return this;
    }

    public FieldBuilder RefCollection(string collection, OnDeleteAction onDelete = OnDeleteAction.Restrict)
    {
        ArgumentException.ThrowIfNullOrEmpty(collection);
        _refCollection = collection;
        _onDelete = onDelete;
        return this;
    }

    public FieldBuilder OnDelete(OnDeleteAction onDelete)
    {
        _onDelete = onDelete;
        return this;
    }

    public FieldDefinition Build() => new(
        _name,
        _type,
        _required,
        _unique,
        _refCollection,
        _onDelete,
        _defaultValue,
        _searchable,
        _min,
        _max,
        _minLength,
        _maxLength,
        _allowedValues);
}

public sealed class CollectionSchemaBuilder
{
    private readonly List<FieldDefinition> _fields = [];
    private readonly List<IndexDefinition> _indexes = [];
    private readonly List<RelationDefinition> _relations = [];
    private string? _description;
    private CollectionMode _mode = CollectionMode.Schemaless;

    public CollectionMode CurrentMode => _mode;

    public static FieldDefinition DefineField(string name, FieldType type, Func<FieldBuilder, FieldBuilder>? configure = null)
    {
        var builder = new FieldBuilder(name, type);
        return (configure is { } apply ? apply(builder) : builder).Build();
    }

    public CollectionSchemaBuilder Description(string? description)
    {
        _description = description;
        return this;
    }

    public CollectionSchemaBuilder Mode(CollectionMode mode)
    {
        _mode = mode;
        return this;
    }

    public CollectionSchemaBuilder Schemaless() => Mode(CollectionMode.Schemaless);

    public CollectionSchemaBuilder StrictSchema() => Mode(CollectionMode.Schema);

    public CollectionSchemaBuilder Schema() => Mode(CollectionMode.Schema);

    public CollectionSchemaBuilder Hybrid() => Mode(CollectionMode.Hybrid);

    public CollectionSchemaBuilder Field(FieldDefinition field)
    {
        ArgumentNullException.ThrowIfNull(field);
        ArgumentException.ThrowIfNullOrEmpty(field.Name);
        _fields.Add(field);
        return this;
    }

    public CollectionSchemaBuilder Field(string name, FieldType type, Func<FieldBuilder, FieldBuilder>? configure = null) =>
        Field(DefineField(name, type, configure));

    public CollectionSchemaBuilder Text(
        string name,
        bool required = false,
        bool unique = false,
        bool searchable = false,
        string? defaultValue = null,
        int? minLength = null,
        int? maxLength = null,
        IReadOnlyList<string>? allowedValues = null) =>
        Field(name, FieldType.Text, f => f
            .Required(required)
            .Unique(unique)
            .Searchable(searchable)
            .DefaultValue(defaultValue)
            .Length(minLength, maxLength)
            .AllowedValues(allowedValues ?? []));

    public CollectionSchemaBuilder Whole(
        string name,
        bool required = false,
        bool unique = false,
        string? defaultValue = null,
        long? min = null,
        long? max = null) =>
        Field(name, FieldType.Whole, f => f.Required(required).Unique(unique).DefaultValue(defaultValue).Range(min, max));

    public CollectionSchemaBuilder Real(
        string name,
        bool required = false,
        bool unique = false,
        string? defaultValue = null,
        double? min = null,
        double? max = null) =>
        Field(name, FieldType.Real, f => f.Required(required).Unique(unique).DefaultValue(defaultValue).Range(min, max));

    public CollectionSchemaBuilder Bool(string name, bool required = false, string? defaultValue = null) =>
        Field(name, FieldType.Bool, f => f.Required(required).DefaultValue(defaultValue));

    public CollectionSchemaBuilder DateTime(string name, bool required = false, bool unique = false, string? defaultValue = null) =>
        Field(name, FieldType.DateTime, f => f.Required(required).Unique(unique).DefaultValue(defaultValue));

    public CollectionSchemaBuilder Json(string name, bool required = false, bool searchable = false, string? defaultValue = null) =>
        Field(name, FieldType.Json, f => f.Required(required).Searchable(searchable).DefaultValue(defaultValue));

    public CollectionSchemaBuilder Ref(
        string name,
        string refCollection,
        OnDeleteAction onDelete = OnDeleteAction.Restrict,
        bool required = false,
        bool unique = false) =>
        Field(name, FieldType.Ref, f => f.RefCollection(refCollection, onDelete).Required(required).Unique(unique));

    public CollectionSchemaBuilder Index(string name, params ReadOnlySpan<string> fields) => AddIndex(name, unique: false, fields);

    public CollectionSchemaBuilder UniqueIndex(string name, params ReadOnlySpan<string> fields) => AddIndex(name, unique: true, fields);

    public CollectionSchemaBuilder Relation(
        string name,
        string targetCollection,
        string localField,
        string targetField = "id",
        bool many = false)
    {
        _relations.Add(DefineRelation(name, targetCollection, localField, targetField, many));
        return this;
    }

    public static RelationDefinition DefineRelation(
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
        return new RelationDefinition(name, targetCollection, localField, targetField, many);
    }

    public CreateCollectionRequest Build(string collectionName)
    {
        ArgumentException.ThrowIfNullOrEmpty(collectionName);
        return new CreateCollectionRequest(
            collectionName,
            _mode,
            _fields.Count > 0 ? [.. _fields] : null,
            _indexes.Count > 0 ? [.. _indexes] : null,
            _relations.Count > 0 ? [.. _relations] : null)
        {
            Description = _description,
        };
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
