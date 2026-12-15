using System.IO.Compression;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Analytics;

public sealed class CachedAnalyticsJson(byte[] raw) : IResult
{
    private readonly Lock _gate = new();
    private byte[]? _gzip;
    private byte[]? _brotli;

    internal static CachedAnalyticsJson Create<T>(T value) =>
        new(JsonSerializer.SerializeToUtf8Bytes(value, ServerJson.Options));

    public async Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        var response = httpContext.Response;
        response.ContentType = "application/json; charset=utf-8";
        var bytes = raw;
        var feature = httpContext.Features.Get<IHttpResponseBodyFeature>() as ThresholdCompressionFeature;
        var minimumBytes = feature?.MinimumBytes ?? ThresholdCompressionMiddleware.ResolveMinimumBytes(httpContext);
        if (raw.Length >= minimumBytes)
        {
            ThresholdCompressionFeature.AppendVaryAcceptEncoding(response.Headers);
            if (feature is not null)
            {
                var brotli = feature.Kind == ThresholdCompressionKind.Brotli;
                bytes = Compressed(brotli);
                response.Headers.ContentEncoding = brotli ? "br" : "gzip";
            }
        }

        response.ContentLength = bytes.Length;
        await response.BodyWriter.WriteAsync(bytes, httpContext.RequestAborted);
    }

    private byte[] Compressed(bool brotli)
    {
        ref var slot = ref (brotli ? ref _brotli : ref _gzip);
        if (Volatile.Read(ref slot) is { } cached) { return cached; }

        lock (_gate)
        {
            if (slot is not null) { return slot; }
            using var output = new MemoryStream(Math.Max(256, raw.Length / 4));
            using (Stream compressor = brotli
                ? new BrotliStream(output, CompressionLevel.Fastest, leaveOpen: true)
                : new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
            {
                compressor.Write(raw);
            }

            var bytes = output.ToArray();
            Volatile.Write(ref slot, bytes);
            return bytes;
        }
    }
}
