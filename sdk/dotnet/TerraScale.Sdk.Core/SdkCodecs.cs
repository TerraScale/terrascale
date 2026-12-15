using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale.Sdk;

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false, AllowMultiple = false)]
public sealed class TerraScaleDocumentAttribute : Attribute
{
}

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false, AllowMultiple = false)]
public sealed class TerraScaleCollectionAttribute : Attribute
{
    public TerraScaleCollectionAttribute(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        Name = name;
    }

    public string Name { get; }
}

public interface ITerraScaleDocumentCodec<T>
{
    string? CollectionName { get; }

    JsonTypeInfo<T> TypeInfo { get; }

    T? Read(ref Utf8JsonReader reader);

    void Write(Utf8JsonWriter writer, T value);
}

public abstract class TerraScaleDocumentCodec<T> : JsonConverter<T>, ITerraScaleDocumentCodec<T>
{
    private JsonTypeInfo<T>? _typeInfo;

    public virtual string? CollectionName => null;

    public JsonTypeInfo<T> TypeInfo => _typeInfo ??= JsonMetadataServices.CreateValueInfo<T>(TerraScaleCoreJson.CodecOptions, this);

    public abstract T? Read(ref Utf8JsonReader reader);

    public abstract void Write(Utf8JsonWriter writer, T value);

    public sealed override T? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        Read(ref reader);

    public sealed override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
        Write(writer, value);
}

public static class TerraScaleCodecRegistry
{
    public static void Register<T>(ITerraScaleDocumentCodec<T> codec)
    {
        ArgumentNullException.ThrowIfNull(codec);
        Slot<T>.Codec = codec;
        Slot<T>.TypeInfo = null;
        if (codec.CollectionName is { Length: > 0 } name)
        {
            Slot<T>.CollectionName = name;
        }
    }

    public static void RegisterCollectionName<T>(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        Slot<T>.CollectionName = name;
    }

    public static bool TryGetCodec<T>([NotNullWhen(true)] out ITerraScaleDocumentCodec<T>? codec)
    {
        codec = Slot<T>.Codec;
        return codec is not null;
    }

    public static bool TryGetCollectionName<T>([NotNullWhen(true)] out string? name)
    {
        name = Slot<T>.CollectionName;
        return name is not null;
    }

    public static bool TryGetTypeInfo<T>([NotNullWhen(true)] out JsonTypeInfo<T>? typeInfo)
    {
        if (Slot<T>.TypeInfo is { } cached)
        {
            typeInfo = cached;
            return true;
        }
        if (Slot<T>.Codec is { } codec)
        {
            typeInfo = Slot<T>.TypeInfo = codec.TypeInfo;
            return true;
        }
        typeInfo = null;
        return false;
    }

    public static JsonTypeInfo<T> Resolve<T>(JsonSerializerOptions? options = null)
    {
        if (options is not null && options.TryGetTypeInfo(typeof(T), out var fromOptions) && fromOptions is JsonTypeInfo<T> typedOptions)
        {
            return typedOptions;
        }
        if (TryGetTypeInfo<T>(out var generated))
        {
            return generated;
        }
        if (TerraScaleCoreJson.Fallback.TryGetTypeInfo(typeof(T), out var fromWire) && fromWire is JsonTypeInfo<T> typedWire)
        {
            return typedWire;
        }
        throw MissingCodecException<T>();
    }

    public static (JsonTypeInfo<T> TypeInfo, ITerraScaleDocumentCodec<T>? Codec) ResolveWithCodec<T>(JsonSerializerOptions? options = null)
    {
        if (options is not null && options.TryGetTypeInfo(typeof(T), out var fromOptions) && fromOptions is JsonTypeInfo<T> typedOptions)
        {
            return (typedOptions, null);
        }
        if (Slot<T>.Codec is { } codec)
        {
            var info = Slot<T>.TypeInfo ??= codec.TypeInfo;
            return (info, codec);
        }
        if (TerraScaleCoreJson.Fallback.TryGetTypeInfo(typeof(T), out var fromWire) && fromWire is JsonTypeInfo<T> typedWire)
        {
            return (typedWire, null);
        }
        throw MissingCodecException<T>();
    }

    internal static NotSupportedException MissingCodecException<T>() =>
        new(
            $"No TerraScale JSON codec or JsonTypeInfo is registered for '{typeof(T).FullName}'. "
            + "Add [TerraScaleDocument] or [TerraScaleCollection(\"name\")] to the type, pass JsonTypeInfo<T> explicitly, "
            + "or configure TerraScaleClientOptions.TypeInfoResolver (or opt into reflection via SdkJson.CreateReflectionOptions()).");

    private static class Slot<T>
    {
        public static ITerraScaleDocumentCodec<T>? Codec;
        public static JsonTypeInfo<T>? TypeInfo;
        public static string? CollectionName;
    }
}
