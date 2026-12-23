using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale;

internal sealed partial class SdkWireJsonContext
{
    private JsonTypeInfo<QueryRequest>? _fastQueryRequest;
    private JsonTypeInfo<QueryRequest>? _computedQueryRequest;
    private JsonTypeInfo<AggregateRequest>? _aggregateRequest;

    public JsonTypeInfo<QueryRequest> QueryRequest => _fastQueryRequest ??= CreateQueryRequestTypeInfo(Options);

    public JsonTypeInfo<AggregateRequest> AggregateRequest => _aggregateRequest ??= CreateAggregateRequestTypeInfo(Options);

    internal JsonTypeInfo<QueryRequest> CreateQueryRequestTypeInfo(JsonSerializerOptions options) =>
        CreateQueryRequestTypeInfo(options, WriteQueryRequest);

    internal JsonTypeInfo<AggregateRequest> CreateAggregateRequestTypeInfo(JsonSerializerOptions options)
    {
        var values = new JsonObjectInfoValues<AggregateRequest>
        {
            ObjectCreator = null,
            ObjectWithParameterizedConstructorCreator = static args => new AggregateRequest(
                (FilterNode?)args[0],
                (IReadOnlyList<string>?)args[1],
                (IReadOnlyList<AggregateMetric>?)args[2]),
            PropertyMetadataInitializer = _ => ExpressionEntries.WithGroups(GeneratedAggregateRequestPropInit(options)),
            ConstructorParameterMetadataInitializer = GeneratedAggregateRequestCtorParamInit,
            ConstructorAttributeProviderFactory = () => GeneratedAggregateRequest.ConstructorAttributeProvider!,
            SerializeHandler = null,
#if NET11_0_OR_GREATER
            PolymorphismOptions = new JsonPolymorphismOptions(),
#endif
        };
        var typeInfo = JsonMetadataServices.CreateObjectInfo(options, values);
        typeInfo.NumberHandling = null;
        typeInfo.OriginatingResolver = this;
        return typeInfo;
    }

    private JsonTypeInfo<QueryRequest> CreateQueryRequestTypeInfo(JsonSerializerOptions options, Action<Utf8JsonWriter, QueryRequest?>? serializeHandler)
    {
        var values = new JsonObjectInfoValues<QueryRequest>
        {
            ObjectCreator = null,
            ObjectWithParameterizedConstructorCreator = static args => new QueryRequest(
                (FilterNode?)args[0],
                (IReadOnlyList<SortSpec>?)args[1],
                (IReadOnlyList<IncludeSpec>?)args[2],
                (IReadOnlyList<string>?)args[3],
                (int)args[4],
                (int)args[5]),
            PropertyMetadataInitializer = _ => ExpressionEntries.WithComputed(GeneratedQueryRequestPropInit(options)),
            ConstructorParameterMetadataInitializer = GeneratedQueryRequestCtorParamInit,
            ConstructorAttributeProviderFactory = () => GeneratedQueryRequest.ConstructorAttributeProvider!,
            SerializeHandler = serializeHandler,
#if NET11_0_OR_GREATER
            PolymorphismOptions = new JsonPolymorphismOptions(),
#endif
        };
        var typeInfo = JsonMetadataServices.CreateObjectInfo(options, values);
        typeInfo.NumberHandling = null;
        typeInfo.OriginatingResolver = this;
        return typeInfo;
    }

    private void WriteQueryRequest(Utf8JsonWriter writer, QueryRequest? value)
    {
        if (value is { Computed.Count: > 0 })
        {
            JsonSerializer.Serialize(writer, value, _computedQueryRequest ??= CreateQueryRequestTypeInfo(Options, null));
            return;
        }
        if (value is null || !QueryJsonFastPath.TryWrite(writer, value))
        {
            GeneratedQueryRequestSerializeHandler(writer, value);
        }
    }
}

internal sealed class SdkJsonContext : JsonSerializerContext, IJsonTypeInfoResolver
{
    public static readonly SdkJsonContext Instance = new();

    private SdkJsonContext()
        : base(new JsonSerializerOptions(SdkWireJsonContext.Default.Options))
    {
    }

    protected override JsonSerializerOptions? GeneratedSerializerOptions => SdkWireJsonContext.Default.Options;

    public override JsonTypeInfo? GetTypeInfo(Type type)
    {
        Options.TryGetTypeInfo(type, out var typeInfo);
        return typeInfo;
    }

    JsonTypeInfo? IJsonTypeInfoResolver.GetTypeInfo(Type type, JsonSerializerOptions options) =>
        ReferenceEquals(options, SdkJson.Options) && type == typeof(QueryRequest)
            ? SdkWireJsonContext.Default.CreateQueryRequestTypeInfo(options)
            : ReferenceEquals(options, SdkJson.Options) && type == typeof(AggregateRequest)
                ? SdkWireJsonContext.Default.CreateAggregateRequestTypeInfo(options)
                : ((IJsonTypeInfoResolver)SdkWireJsonContext.Default).GetTypeInfo(type, options);

    public override string ToString() => typeof(SdkWireJsonContext).ToString();
}
