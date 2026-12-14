using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using TerraScale.Endpoints.Binding;
using JsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;

namespace TerraScale.Endpoints;

internal static class EndpointJson
{
    private const string JsonContentType = "application/json; charset=utf-8";
    private const int InitialResponseBufferCapacity = 1024;
    private const int MaxPooledResponseBufferCapacity = 65_536;
    private const int PipeChunkSize = 4096;

    [ThreadStatic]
    private static ArrayBufferWriter<byte>? sharedResponseBuffer;

    [ThreadStatic]
    private static Utf8JsonWriter? sharedResponseWriter;

    private static readonly ConditionalWeakTable<JsonSerializerOptions, JsonSerializerOptions> Fallbacks = [];

    internal static JsonTypeInfo<TRequest> GetRequestTypeInfo<TRequest>(IServiceProvider services) =>
        GetTypeInfo<TRequest>(services);

    internal static JsonTypeInfo<T> GetTypeInfo<T>(IServiceProvider services) =>
        (JsonTypeInfo<T>)GetTypeInfo(GetSerializerOptions(services), typeof(T));

    internal static JsonTypeInfo GetTypeInfo(JsonSerializerOptions options, Type type) =>
        options.TryGetTypeInfo(type, out var registered) ? registered : WithReflection(options).GetTypeInfo(type);

    internal static JsonSerializerOptions GetSerializerOptions(IServiceProvider services) =>
        services.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;

    internal static void EnsureResolvers(JsonSerializerOptions options)
    {
        var chain = options.TypeInfoResolverChain;
        if (!chain.Any(static resolver => resolver is DefaultJsonTypeInfoResolver))
        {
            chain.Add(CreateReflectionResolver());
        }
    }

    private static JsonSerializerOptions WithReflection(JsonSerializerOptions options) =>
        Fallbacks.GetValue(options, static source => new JsonSerializerOptions(source)
        {
            TypeInfoResolver = JsonTypeInfoResolver.Combine(source.TypeInfoResolver, CreateReflectionResolver()),
        });

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Reflection metadata only serves types no registered JsonTypeInfo resolver supplies; TerraScale hosts run on the JIT runtime.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Reflection metadata only serves types no registered JsonTypeInfo resolver supplies; Native AOT hosts register every contract.")]
    private static DefaultJsonTypeInfoResolver CreateReflectionResolver() => new();

    internal static (JsonTypeInfo<TResponse>? TypeInfo, IUnionResponseWriter<TResponse>? UnionWriter, IReadOnlyList<(Type? Type, int StatusCode, string? ContentType)>? UnionProduces)
        ResolveResponse<TResponse>(IServiceProvider services)
    {
        if (services.GetService<IUnionResponseWriterFactory<TResponse>>() is { } factory)
        {
            var registry = services.GetRequiredService<EndpointOptions>().Responses;
            List<(Type? Type, int StatusCode, string? ContentType)> produces = [];
            var writer = factory.Create(services, registry, (type, status, contentType) => produces.Add((type, status, contentType)));
            return (null, writer, produces);
        }

        if (typeof(IResult).IsAssignableFrom(typeof(TResponse)) || typeof(TResponse) == typeof(string))
        {
            return (null, null, null);
        }

        return (GetTypeInfo<TResponse>(services), null, null);
    }

    internal static bool IsUtf8JsonContentType(string? contentType) =>
        contentType is not null
        && (contentType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
            || contentType.Equals(JsonContentType, StringComparison.OrdinalIgnoreCase)
            || contentType.Equals("application/json;charset=utf-8", StringComparison.OrdinalIgnoreCase));

    internal static ValueTask<Bound<TRequest>> ReadBodyAsync<TRequest>(
        HttpContext context,
        JsonTypeInfo<TRequest> typeInfo,
        CancellationToken cancellationToken)
    {
        if (!IsUtf8JsonContentType(context.Request.ContentType) && !context.Request.HasJsonContentType())
        {
            return ValueTask.FromResult<Bound<TRequest>>(new UnsupportedMediaType("Expected a JSON request body."));
        }

        return ReadJsonAsync(context, typeInfo, cancellationToken);
    }

    internal static ValueTask<Bound<TRequest>> ReadJsonAsync<TRequest>(
        HttpContext context,
        JsonTypeInfo<TRequest> typeInfo,
        CancellationToken cancellationToken)
    {
        if (context.Request.ContentLength is > 0 && IsUtf8JsonContentType(context.Request.ContentType))
        {
            var reader = context.Request.BodyReader;
            if (reader.TryRead(out var readResult))
            {
                if (readResult.IsCompleted && !readResult.IsCanceled && readResult.Buffer.IsSingleSegment)
                {
                    var span = readResult.Buffer.FirstSpan;
                    TRequest? fastRequest;
                    try
                    {
                        fastRequest = JsonSerializer.Deserialize(span, typeInfo);
                    }
                    catch (JsonException)
                    {
                        return ValueTask.FromResult<Bound<TRequest>>(new Validation("The JSON request body is invalid."));
                    }
                    catch (Exception exception) when (IsConverterFailure(exception))
                    {
                        return ValueTask.FromResult<Bound<TRequest>>(new Validation("The JSON request body is invalid."));
                    }
                    finally
                    {
                        reader.AdvanceTo(readResult.Buffer.End);
                    }

                    return ValueTask.FromResult<Bound<TRequest>>(
                        fastRequest is null ? new Validation("A JSON request body is required.") : fastRequest);
                }

                reader.AdvanceTo(readResult.Buffer.Start);
            }
        }

        return ReadJsonSlowAsync(context, typeInfo, cancellationToken);
    }

    private static async ValueTask<Bound<TRequest>> ReadJsonSlowAsync<TRequest>(
        HttpContext context,
        JsonTypeInfo<TRequest> typeInfo,
        CancellationToken cancellationToken)
    {
        TRequest? request;
        try
        {
            request = context.Request.ContentLength is > 0 && IsUtf8JsonContentType(context.Request.ContentType)
                ? await JsonSerializer.DeserializeAsync(context.Request.BodyReader, typeInfo, cancellationToken).ConfigureAwait(false)
                : await context.Request.ReadFromJsonAsync(typeInfo, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return new Validation("The JSON request body is invalid.");
        }
        catch (Exception exception) when (IsConverterFailure(exception))
        {
            return new Validation("The JSON request body is invalid.");
        }
        catch (InvalidOperationException) when (GetEncoding(context.Request) is null)
        {
            return UnsupportedCharset();
        }
        catch (DecoderFallbackException)
        {
            return new Validation("The request body is not valid for its declared charset.");
        }
        catch (ArgumentException) when (GetEncoding(context.Request) is not { CodePage: 65001 })
        {
            return new Validation("The request body is not valid for its declared charset.");
        }

        return request is null ? new Validation("A JSON request body is required.") : request;
    }

    internal static bool IsConverterFailure(Exception exception) => exception is FormatException or OverflowException;

    internal static Encoding? GetEncoding(HttpRequest request)
    {
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var mediaType) || !mediaType.Charset.HasValue)
        {
            return Encoding.UTF8;
        }

        try
        {
            return mediaType.Encoding;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    internal static UnsupportedMediaType UnsupportedCharset() => new("The request charset is not supported.");

    internal static Task RespondAsync<TResponse>(
        HttpContext context,
        ValueTask<TResponse> handled,
        JsonTypeInfo<TResponse>? typeInfo,
        IUnionResponseWriter<TResponse>? unionWriter) =>
        handled.IsCompletedSuccessfully
            ? WriteResponseAsync(context, handled.Result, typeInfo, unionWriter)
            : AwaitAsync(context, handled, typeInfo, unionWriter);

    private static async Task AwaitAsync<TResponse>(
        HttpContext context,
        ValueTask<TResponse> handled,
        JsonTypeInfo<TResponse>? typeInfo,
        IUnionResponseWriter<TResponse>? unionWriter) =>
        await WriteResponseAsync(context, await handled.ConfigureAwait(false), typeInfo, unionWriter).ConfigureAwait(false);

    private static Task WriteResponseAsync<TResponse>(
        HttpContext context,
        TResponse response,
        JsonTypeInfo<TResponse>? typeInfo,
        IUnionResponseWriter<TResponse>? unionWriter)
    {
        if (unionWriter is not null)
        {
            return unionWriter.WriteAsync(context, response);
        }

        if (response is IResult result)
        {
            return result.ExecuteAsync(context);
        }

        if (response is string text)
        {
            return WriteTextAsync(context, text);
        }

        if (typeInfo is null)
        {
            throw new InvalidOperationException(response is null
                ? "An endpoint returning IResult or string must not return null."
                : "No response serializer is available for this endpoint.");
        }

        return WriteBufferedJsonAsync(context, response, typeInfo);
    }

    private static Task WriteBufferedJsonAsync<TResponse>(HttpContext context, TResponse value, JsonTypeInfo<TResponse> typeInfo)
    {
        var options = typeInfo.Options;
        var buffer = RentResponseBuffer();
        var useSharedWriter = options.Encoder is null && !options.WriteIndented && options.MaxDepth == 0;
        var writer = useSharedWriter
            ? RentResponseWriter(buffer)
            : new Utf8JsonWriter(buffer, new JsonWriterOptions
            {
                Encoder = options.Encoder,
                Indented = options.WriteIndented,
                IndentCharacter = options.IndentCharacter,
                IndentSize = options.IndentSize,
                NewLine = options.NewLine,
                MaxDepth = options.MaxDepth,
            });
        PipeWriter pipe;
        try
        {
            JsonSerializer.Serialize(writer, value, typeInfo);
            writer.Flush();
            var written = buffer.WrittenSpan;
            var response = context.Response;
            response.ContentType = JsonContentType;
            response.ContentLength = written.Length;
            pipe = response.BodyWriter;
            CopyToPipe(pipe, written);
        }
        finally
        {
            if (useSharedWriter)
            {
                ReturnResponseWriter(writer);
            }
            else
            {
                writer.Dispose();
            }

            ReturnResponseBuffer(buffer);
        }

        var flush = pipe.FlushAsync(context.RequestAborted);
        return flush.IsCompletedSuccessfully ? Task.CompletedTask : AwaitFlushAsync(flush);
    }

    private static ArrayBufferWriter<byte> RentResponseBuffer()
    {
        var buffer = sharedResponseBuffer;
        if (buffer is not null)
        {
            sharedResponseBuffer = null;
            buffer.ResetWrittenCount();
            return buffer;
        }

        return new ArrayBufferWriter<byte>(InitialResponseBufferCapacity);
    }

    private static void ReturnResponseBuffer(ArrayBufferWriter<byte> buffer)
    {
        buffer.ResetWrittenCount();
        if (buffer.Capacity <= MaxPooledResponseBufferCapacity)
        {
            sharedResponseBuffer = buffer;
        }
    }

    private static Utf8JsonWriter RentResponseWriter(ArrayBufferWriter<byte> buffer)
    {
        var writer = sharedResponseWriter;
        if (writer is not null)
        {
            sharedResponseWriter = null;
            writer.Reset(buffer);
            return writer;
        }

        return new Utf8JsonWriter(buffer);
    }

    private static void ReturnResponseWriter(Utf8JsonWriter writer)
    {
        writer.Reset();
        sharedResponseWriter = writer;
    }

    private static void CopyToPipe(PipeWriter pipe, ReadOnlySpan<byte> source)
    {
        while (!source.IsEmpty)
        {
            var dest = pipe.GetSpan(Math.Min(source.Length, PipeChunkSize));
            var toCopy = Math.Min(source.Length, dest.Length);
            source[..toCopy].CopyTo(dest);
            pipe.Advance(toCopy);
            source = source[toCopy..];
        }
    }

    private static async Task AwaitFlushAsync(ValueTask<FlushResult> flush) => await flush.ConfigureAwait(false);

    internal static Task WriteTextAsync(HttpContext context, string text)
    {
        context.Response.ContentType ??= "text/plain; charset=utf-8";
        return context.Response.WriteAsync(text);
    }
}
