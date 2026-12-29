using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http.Features;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

internal readonly struct DirectJsonReadRequestOutcome<TRequest> : IDisposable
    where TRequest : class
{
    private readonly PooledUtf8Body _rawBody;

    private DirectJsonReadRequestOutcome(
        ReadCacheEntry? cacheHit,
        IResult? error,
        TRequest? request,
        PooledUtf8Body rawBody,
        RawReadCacheKey? admission)
    {
        CacheHit = cacheHit;
        Error = error;
        Request = request;
        _rawBody = rawBody;
        Admission = admission;
    }

    public ReadCacheEntry? CacheHit { get; }

    public IResult? Error { get; }

    public TRequest? Request { get; }

    public RawReadCacheKey? Admission { get; }

    public ReadOnlySpan<byte> RawUtf8Span => _rawBody.Span.IsEmpty ? "{}"u8 : _rawBody.Span;

    public static DirectJsonReadRequestOutcome<TRequest> Hit(ReadCacheEntry entry) =>
        new(entry, null, null, default, null);

    public static DirectJsonReadRequestOutcome<TRequest> Fail(IResult error) =>
        new(null, error, null, default, null);

    public static DirectJsonReadRequestOutcome<TRequest> Parsed(TRequest request, RawReadCacheKey? admission, PooledUtf8Body rawBody = default) =>
        new(null, null, request, rawBody, admission);

    public void Dispose() => _rawBody.Dispose();
}

internal static class DirectJsonReadRequest
{
    public static ValueTask<DirectJsonReadRequestOutcome<TRequest>> ReadOrCacheAsync<TRequest>(
        HttpContext context,
        ReadResponseCache readCache,
        ReadCacheKind kind,
        string dbKey,
        string collection,
        bool canCache,
        long writeEpoch,
        CancellationToken cancellationToken)
        where TRequest : class
    {
        var request = context.Request;
        var contentLength = request.ContentLength;
        var contentType = request.ContentType;
        var hasBody = contentLength > 0
            || context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true;

        if (!hasBody)
        {
            return ValueTask.FromResult(HandleEmptyObject<TRequest>(readCache, kind, dbKey, collection, canCache, writeEpoch));
        }

        if (contentLength is > 0 && DirectJson.IsUtf8JsonContentType(contentType))
        {
            var reader = request.BodyReader;
            if (reader.TryRead(out var readResult))
            {
                if (readResult.IsCompleted && !readResult.IsCanceled && readResult.Buffer.IsSingleSegment)
                {
                    return ValueTask.FromResult(ProcessSingleSegment<TRequest>(
                        reader,
                        readResult,
                        readCache,
                        kind,
                        dbKey,
                        collection,
                        canCache,
                        writeEpoch));
                }

                reader.AdvanceTo(readResult.Buffer.Start);
            }
        }
        else if (string.IsNullOrEmpty(contentType) && contentLength is null)
        {
            return ReadEmptyOrUnsupportedAsync<TRequest>(
                request,
                readCache,
                kind,
                dbKey,
                collection,
                canCache,
                writeEpoch,
                cancellationToken);
        }

        return ReadSlowAsync<TRequest>(
            context,
            readCache,
            kind,
            dbKey,
            collection,
            canCache,
            writeEpoch,
            cancellationToken);
    }

    private static DirectJsonReadRequestOutcome<TRequest> ProcessSingleSegment<TRequest>(
        System.IO.Pipelines.PipeReader reader,
        System.IO.Pipelines.ReadResult readResult,
        ReadResponseCache readCache,
        ReadCacheKind kind,
        string dbKey,
        string collection,
        bool canCache,
        long writeEpoch)
        where TRequest : class
    {
        try
        {
            var span = StripBom(readResult.Buffer.FirstSpan);
            if (span.IsEmpty)
            {
                return DirectJsonReadRequestOutcome<TRequest>.Fail(
                    RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "The JSON request body is invalid."));
            }

            RawReadCacheKey? admission = null;
            if (canCache && readCache.LookupRaw(kind, dbKey, collection, span, writeEpoch, out admission) is { } hit)
            {
                return DirectJsonReadRequestOutcome<TRequest>.Hit(hit);
            }

            var parsed = Deserialize<TRequest>(span, out var error);
            if (error is not null || parsed is null)
            {
                return DirectJsonReadRequestOutcome<TRequest>.Fail(error!);
            }

            PooledUtf8Body rawCopy = default;
            if (admission.HasValue)
            {
                var rented = ArrayPool<byte>.Shared.Rent(span.Length);
                span.CopyTo(rented);
                rawCopy = new PooledUtf8Body(rented, 0, span.Length);
            }

            return DirectJsonReadRequestOutcome<TRequest>.Parsed(parsed, admission, rawCopy);
        }
        finally
        {
            reader.AdvanceTo(readResult.Buffer.End);
        }
    }

    private static async ValueTask<DirectJsonReadRequestOutcome<TRequest>> ReadEmptyOrUnsupportedAsync<TRequest>(
        HttpRequest request,
        ReadResponseCache readCache,
        ReadCacheKind kind,
        string dbKey,
        string collection,
        bool canCache,
        long writeEpoch,
        CancellationToken cancellationToken)
        where TRequest : class
    {
        var probe = new byte[1];
        if (await request.Body.ReadAsync(probe, cancellationToken).ConfigureAwait(false) > 0)
        {
            return DirectJsonReadRequestOutcome<TRequest>.Fail(
                RequestAuth.ErrorResult(StatusCodes.Status415UnsupportedMediaType, "unsupported_media_type", "Expected a JSON request body."));
        }

        return HandleEmptyObject<TRequest>(readCache, kind, dbKey, collection, canCache, writeEpoch);
    }

    private static async ValueTask<DirectJsonReadRequestOutcome<TRequest>> ReadSlowAsync<TRequest>(
        HttpContext context,
        ReadResponseCache readCache,
        ReadCacheKind kind,
        string dbKey,
        string collection,
        bool canCache,
        long writeEpoch,
        CancellationToken cancellationToken)
        where TRequest : class
    {
        var bodyOutcome = await DirectJson.ReadJsonBodyUtf8Async(context, cancellationToken).ConfigureAwait(false);
        return bodyOutcome switch
        {
            IResult errorResult => DirectJsonReadRequestOutcome<TRequest>.Fail(errorResult),
            PooledUtf8Body body => ProcessPooledBody<TRequest>(body, readCache, kind, dbKey, collection, canCache, writeEpoch),
        };
    }

    private static DirectJsonReadRequestOutcome<TRequest> ProcessPooledBody<TRequest>(
        PooledUtf8Body body,
        ReadResponseCache readCache,
        ReadCacheKind kind,
        string dbKey,
        string collection,
        bool canCache,
        long writeEpoch)
        where TRequest : class
    {
        var handedOff = false;
        try
        {
            var span = body.Span;
            RawReadCacheKey? admission = null;
            if (canCache && readCache.LookupRaw(kind, dbKey, collection, span, writeEpoch, out admission) is { } hit)
            {
                return DirectJsonReadRequestOutcome<TRequest>.Hit(hit);
            }

            var parsed = Deserialize<TRequest>(span, out var error);
            if (error is not null || parsed is null)
            {
                return DirectJsonReadRequestOutcome<TRequest>.Fail(error!);
            }

            if (admission.HasValue)
            {
                handedOff = true;
                return DirectJsonReadRequestOutcome<TRequest>.Parsed(parsed, admission, body);
            }

            return DirectJsonReadRequestOutcome<TRequest>.Parsed(parsed, null);
        }
        finally
        {
            if (!handedOff)
            {
                body.Dispose();
            }
        }
    }

    private static DirectJsonReadRequestOutcome<TRequest> HandleEmptyObject<TRequest>(
        ReadResponseCache readCache,
        ReadCacheKind kind,
        string dbKey,
        string collection,
        bool canCache,
        long writeEpoch)
        where TRequest : class
    {
        RawReadCacheKey? admission = null;
        if (canCache && readCache.LookupRaw(kind, dbKey, collection, "{}"u8, writeEpoch, out admission) is { } hit)
        {
            return DirectJsonReadRequestOutcome<TRequest>.Hit(hit);
        }

        var parsed = Deserialize<TRequest>("{}"u8, out var error);
        if (error is not null || parsed is null)
        {
            return DirectJsonReadRequestOutcome<TRequest>.Fail(error!);
        }

        return DirectJsonReadRequestOutcome<TRequest>.Parsed(parsed, admission);
    }

    private static TRequest? Deserialize<TRequest>(ReadOnlySpan<byte> utf8, out IResult? error)
        where TRequest : class
    {
        try
        {
            var value = JsonSerializer.Deserialize(utf8, TypeInfoCache<TRequest>.Instance);
            if (value is null)
            {
                error = RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "A JSON request body is required.");
                return null;
            }

            error = null;
            return value;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or OverflowException)
        {
            error = RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", ex is RequestShapeException shape ? shape.Message : "The JSON request body is invalid.");
            return null;
        }
    }

    private static ReadOnlySpan<byte> StripBom(ReadOnlySpan<byte> span) =>
        span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF
            ? span[3..]
            : span;

    private static class TypeInfoCache<TRequest>
    {
        public static readonly JsonTypeInfo<TRequest> Instance =
            (JsonTypeInfo<TRequest>)ServerJson.Options.GetTypeInfo<TRequest>();
    }
}
