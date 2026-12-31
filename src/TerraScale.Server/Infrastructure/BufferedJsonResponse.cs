using System.Buffers;
using System.IO.Compression;
using Microsoft.AspNetCore.Http.Features;

namespace TerraScale.Server.Infrastructure;

internal static class BufferedJsonResponse
{
    private const int SmallPayloadBytes = 8192;
    private static readonly ZLibCompressionOptions GzipOptions = new() { CompressionLevel = 2 };

    [ThreadStatic]
    private static MemoryStream? spareGzipBuffer;

    internal static void NotModified(HttpResponse response, int length)
    {
        response.StatusCode = StatusCodes.Status304NotModified;
        if (length >= ThresholdCompressionMiddleware.DocumentReadMinimumBytes)
        {
            ThresholdCompressionFeature.AppendVaryAcceptEncoding(response.Headers);
        }
    }

    internal static Task WriteAsync(HttpContext context, ReadOnlyMemory<byte> payload, ReadCacheEntry? entry = null)
    {
        var response = context.Response;
        if (payload.Length < ThresholdCompressionMiddleware.DocumentReadMinimumBytes
            || response.StatusCode != StatusCodes.Status200OK
            || !ThresholdCompressionMiddleware.IsDocumentRead(context.Request, context.Features.Get<ParsedDatabaseRouteFeature>())
            || response.Headers.ContainsKey("Content-Encoding") || response.Headers.ContainsKey("Content-Range"))
        {
            return WriteBodyAsync(context, payload);
        }

        ThresholdCompressionFeature.AppendVaryAcceptEncoding(response.Headers);
        var kind = HttpMethods.IsGet(context.Request.Method)
            ? ThresholdCompressionMiddleware.SelectDocumentEncoding(context)
            : (context.Features.Get<IHttpResponseBodyFeature>() as ThresholdCompressionFeature)?.Kind ?? ThresholdCompressionKind.None;
        if (kind == ThresholdCompressionKind.None
            || (payload.Length < ThresholdCompressionMiddleware.DocumentMinimumBytes(kind)
                && (entry is null || Volatile.Read(ref entry.Accessed) == 0 || entry.Owner is null)))
        {
            return WriteBodyAsync(context, payload);
        }

        response.Headers.ContentEncoding = kind == ThresholdCompressionKind.Brotli ? "br" : "gzip";
        if (entry?.Encoded(kind) is { } cached) { return WriteBodyAsync(context, cached); }
        if (payload.Length <= ReadResponseCache.MaxEntryBytes && kind == ThresholdCompressionKind.Brotli)
        {
            return WriteBrotliAsync(context, payload, entry);
        }

        if (kind == ThresholdCompressionKind.Gzip
            && (payload.Length <= SmallPayloadBytes || (entry is not null && Volatile.Read(ref entry.Accessed) != 0 && entry.Owner is not null)))
        {
            return WriteGzipAsync(context, payload, entry);
        }

        return StreamAsync(context, payload, kind);
    }

    private static async Task WriteGzipAsync(HttpContext context, ReadOnlyMemory<byte> payload, ReadCacheEntry? entry)
    {
        var stream = spareGzipBuffer ?? new MemoryStream(Math.Min(SmallPayloadBytes, payload.Length));
        spareGzipBuffer = null;
        try
        {
            using (var compressor = new GZipStream(stream, GzipOptions, leaveOpen: true))
            {
                compressor.Write(payload.Span);
            }

            var encoded = stream.GetBuffer().AsMemory(0, (int)stream.Length);
            if (entry is not null && Volatile.Read(ref entry.Accessed) != 0)
            {
                entry.Owner?.RememberEncoding(entry, ThresholdCompressionKind.Gzip, encoded.Span);
            }

            await WriteBodyAsync(context, encoded);
        }
        finally
        {
            if (stream.Capacity <= SmallPayloadBytes * 2)
            {
                stream.SetLength(0);
                spareGzipBuffer = stream;
            }
            else
            {
                stream.Dispose();
            }
        }
    }

    private static async Task WriteBrotliAsync(HttpContext context, ReadOnlyMemory<byte> payload, ReadCacheEntry? entry)
    {
        var rented = ArrayPool<byte>.Shared.Rent(BrotliEncoder.GetMaxCompressedLength(payload.Length));
        try
        {
            var reusable = entry is not null && Volatile.Read(ref entry.Accessed) != 0 && entry.Owner is not null;
            var quality = reusable && payload.Length <= SmallPayloadBytes ? 3 : 1;
            if (BrotliEncoder.TryCompress(payload.Span, rented, out var length, quality, window: 18))
            {
                var encoded = rented.AsMemory(0, length);
                if (reusable && entry is not null)
                {
                    entry.Owner?.RememberEncoding(entry, ThresholdCompressionKind.Brotli, encoded.Span);
                }

                await WriteBodyAsync(context, encoded);
                return;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }

        await StreamAsync(context, payload, ThresholdCompressionKind.Brotli);
    }

    private static async Task StreamAsync(HttpContext context, ReadOnlyMemory<byte> payload, ThresholdCompressionKind kind)
    {
        var body = context.Response.Body;
        await using Stream compressor = kind == ThresholdCompressionKind.Brotli
            ? new BrotliStream(body, CompressionLevel.Fastest, leaveOpen: true)
            : payload.Length <= ReadResponseCache.MaxEntryBytes
                ? new GZipStream(body, GzipOptions, leaveOpen: true)
                : new GZipStream(body, CompressionLevel.Fastest, leaveOpen: true);
        await compressor.WriteAsync(payload, context.RequestAborted);
    }

    private static Task WriteBodyAsync(HttpContext context, ReadOnlyMemory<byte> payload)
    {
        context.Response.ContentLength = payload.Length;
        var write = context.Response.BodyWriter.WriteAsync(payload, context.RequestAborted);
        return write.IsCompletedSuccessfully ? Task.CompletedTask : write.AsTask();
    }
}
