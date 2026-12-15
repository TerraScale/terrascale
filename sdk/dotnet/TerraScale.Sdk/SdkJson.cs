using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale.Sdk;

public static class SdkJson
{
    private const string ReflectionMessage =
        "Reflection-based JSON serialization is an explicit opt-in that is not trim or Native AOT safe. "
        + "Prefer [TerraScaleDocument], a source-generated JsonSerializerContext, or an explicit JsonTypeInfo<T>.";

    public static readonly JsonSerializerOptions Options = CreateWire();

    public static JsonTypeInfo<T> TypeInfo<T>()
    {
        if (TerraScaleCodecRegistry.TryGetTypeInfo<T>(out var generated))
        {
            return generated;
        }
        if (Options.TryGetTypeInfo(typeof(T), out var fromWire) && fromWire is JsonTypeInfo<T> typedWire)
        {
            return typedWire;
        }
        throw TerraScaleCodecRegistry.MissingCodecException<T>();
    }

    [RequiresUnreferencedCode(ReflectionMessage)]
    [RequiresDynamicCode(ReflectionMessage)]
    public static IJsonTypeInfoResolver CreateReflectionResolver() => new DefaultJsonTypeInfoResolver();

    [RequiresUnreferencedCode(ReflectionMessage)]
    [RequiresDynamicCode(ReflectionMessage)]
    public static JsonSerializerOptions CreateReflectionOptions() =>
        Create(JsonTypeInfoResolver.Combine(SdkWireJsonContext.Default, new DefaultJsonTypeInfoResolver()));

    internal static JsonSerializerOptions CreateUserOptions(IJsonTypeInfoResolver resolver)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        return Create(JsonTypeInfoResolver.Combine(resolver, SdkWireJsonContext.Default));
    }

    private static JsonSerializerOptions CreateWire()
    {
        var options = Create(SdkJsonContext.Instance);
        TerraScaleCoreJson.UseWireOptions(options);
        return options;
    }

    private static JsonSerializerOptions Create(IJsonTypeInfoResolver resolver)
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            TypeInfoResolver = resolver,
        };
        options.MakeReadOnly();
        return options;
    }
}

internal sealed class PooledBufferWriter : IBufferWriter<byte>, IDisposable
{
    public const int DefaultCapacity = 512;

    private byte[]? _buffer;
    private int _written;

    public PooledBufferWriter(int initialCapacity = DefaultCapacity) =>
        _buffer = ArrayPool<byte>.Shared.Rent(Math.Max(initialCapacity, 1));

    public int WrittenCount => _written;

    public int FreeCapacity => (_buffer?.Length ?? 0) - _written;

    public ReadOnlyMemory<byte> WrittenMemory => Buffer.AsMemory(0, _written);

    public ReadOnlySpan<byte> WrittenSpan => Buffer.AsSpan(0, _written);

    private byte[] Buffer => _buffer ?? throw new ObjectDisposedException(nameof(PooledBufferWriter));

    public void Clear() => _written = 0;

    public void Advance(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, FreeCapacity);
        _written += count;
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        Ensure(sizeHint);
        return Buffer.AsMemory(_written);
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        Ensure(sizeHint);
        return Buffer.AsSpan(_written);
    }

    public void Write(ReadOnlySpan<byte> value)
    {
        value.CopyTo(GetSpan(value.Length));
        _written += value.Length;
    }

    public void Write(byte value)
    {
        GetSpan(1)[0] = value;
        _written++;
    }

    public void Dispose()
    {
        var buffer = _buffer;
        _buffer = null;
        _written = 0;
        if (buffer is not null)
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void Ensure(int sizeHint)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);
        var current = Buffer;
        var needed = Math.Max(sizeHint, 1);
        if (current.Length - _written >= needed)
        {
            return;
        }
        var required = checked(_written + needed);
        var doubled = (int)Math.Min((long)current.Length * 2, Array.MaxLength);
        var next = ArrayPool<byte>.Shared.Rent(Math.Max(required, doubled));
        current.AsSpan(0, _written).CopyTo(next);
        _buffer = next;
        ArrayPool<byte>.Shared.Return(current);
    }
}
