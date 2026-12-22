using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale;

internal sealed partial class SdkWireJsonContext
{
    private JsonTypeInfo<QueryRequest>? _fastQueryRequest;

    public JsonTypeInfo<QueryRequest> QueryRequest => _fastQueryRequest ??= CreateQueryRequestTypeInfo(Options);

    internal JsonTypeInfo<QueryRequest> CreateQueryRequestTypeInfo(JsonSerializerOptions options)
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
            PropertyMetadataInitializer = _ => GeneratedQueryRequestPropInit(options),
            ConstructorParameterMetadataInitializer = GeneratedQueryRequestCtorParamInit,
            ConstructorAttributeProviderFactory = () => GeneratedQueryRequest.ConstructorAttributeProvider!,
            SerializeHandler = WriteQueryRequest,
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
        type == typeof(QueryRequest) && ReferenceEquals(options, SdkJson.Options)
            ? SdkWireJsonContext.Default.CreateQueryRequestTypeInfo(options)
            : ((IJsonTypeInfoResolver)SdkWireJsonContext.Default).GetTypeInfo(type, options);

    public override string ToString() => typeof(SdkWireJsonContext).ToString();
}
