using System.Diagnostics.CodeAnalysis;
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

    internal static async ValueTask<Bound<TRequest>> ReadBodyAsync<TRequest>(
        HttpContext context,
        JsonTypeInfo<TRequest> typeInfo,
        CancellationToken cancellationToken)
    {
        if (!context.Request.HasJsonContentType())
        {
            return new UnsupportedMediaType("Expected a JSON request body.");
        }

        return await ReadJsonAsync(context, typeInfo, cancellationToken).ConfigureAwait(false);
    }

    internal static async ValueTask<Bound<TRequest>> ReadJsonAsync<TRequest>(
        HttpContext context,
        JsonTypeInfo<TRequest> typeInfo,
        CancellationToken cancellationToken)
    {
        TRequest? request;
        try
        {
            request = await context.Request.ReadFromJsonAsync(typeInfo, cancellationToken).ConfigureAwait(false);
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

        return context.Response.WriteAsJsonAsync(response, typeInfo, contentType: null);
    }

    internal static Task WriteTextAsync(HttpContext context, string text)
    {
        context.Response.ContentType ??= "text/plain; charset=utf-8";
        return context.Response.WriteAsync(text);
    }
}
