using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using Microsoft.Extensions.Primitives;
using TerraScale.Server.Infrastructure;
using TerraScale.Storage;
using ZstdSharp;
using ZstdSharp.Unsafe;

namespace TerraScale.Server.Features.Replication;

public readonly record struct ReplicationBodyInvalid(string Reason);

public readonly record struct ReplicationBodyTooLarge(long LimitBytes);

public readonly record struct ReplicationEncodingUnsupported(string Encoding);

public readonly union PushBodyOutcome(ReplicationPushRequest, ReplicationBodyInvalid, ReplicationBodyTooLarge, ReplicationEncodingUnsupported);

public readonly union PushBatchBodyOutcome(ReplicationPushBatchRequest, ReplicationBodyInvalid, ReplicationBodyTooLarge, ReplicationEncodingUnsupported);

public readonly union PullBatchBodyOutcome(ReplicationPullBatchRequest, ReplicationBodyInvalid, ReplicationBodyTooLarge, ReplicationEncodingUnsupported);

public readonly record struct EncodedReplicationPayload(byte[] RawJson, byte[] WirePayload, bool Compressed);

public readonly record struct DecodedPayload(ReadOnlyMemory<byte> Body, long WireBytes);

public readonly union DecodePayloadOutcome(DecodedPayload, ReplicationBodyInvalid, ReplicationBodyTooLarge);

public enum WireEncoding
{
    Identity,
    Zstd,
    Gzip,
    Brotli,
    Unsupported,
}

public static class ReplicationCompression
{
    public const string Encoding = "zstd";
    public const string GzipEncoding = "gzip";
    public const string BrotliEncoding = "br";
    public const string SupportedEncodingsHeader = "X-TerraScale-Encodings";
    public const string SupportedEncodingsValue = "zstd,gzip,br";
    public const string CodecName = "zstd-1";
    public const int Level = 1;
    public const int ThresholdBytes = 512;

    public const int SniffLength = 16;

    public const long MaxControlBytes = 32L * 1024 * 1024;

    public const long MaxControlWireBytes = MaxControlBytes + (MaxControlBytes / 16) + 4096;

    public const int MaxControlWindowLog = 25;

    public const int MaxPushBatchItems = 128;

    public const int MaxPushBatchEntriesTotal = 4096;

    public const int MaxPullBatchItems = 64;

    public const long DefaultPushBatchStoredBytes = 2L * 1024 * 1024;

    public const int MaxEncodedBytesPerStoredByte = 6;

    public const int MaxEncodedBytesPerDocumentByte = 7;

    public const long PullEnvelopeReserveBytes = 1024 * 1024;

    public static long PullPagePayloadBytes(int maxDocumentBytes) =>
        Math.Max(1, (MaxControlBytes - PullEnvelopeReserveBytes - ((long)MaxEncodedBytesPerDocumentByte * maxDocumentBytes)) / MaxEncodedBytesPerStoredByte);

    public static long PushBatchStoredBytes(int maxDocumentBytes) =>
        Math.Min(DefaultPushBatchStoredBytes, PullPagePayloadBytes(maxDocumentBytes));

    private const int StreamBufferBytes = 81920;
    private const int InitialJsonBufferBytes = 4096;
    private const int MaxRetainedBufferBytes = 512 * 1024;
    private const int MaxPooledCompressedBytes = 4 * 1024 * 1024;
    private const ulong MaxFastPathDecodedBytes = 4UL * 1024 * 1024;
    private const ulong MaxFastPathExpansionRatio = 64UL;
    private const ulong FastPathExpansionSlackBytes = 65536UL;
    private const ulong ContentSizeUnknown = unchecked((ulong)-1);
    private const ulong ContentSizeError = unchecked((ulong)-2);
    private const string IdentityEncoding = "identity";

    private static readonly int MaxPooledCompressors = Math.Max(4, Environment.ProcessorCount * 2);
    private static readonly ConcurrentBag<Compressor> CompressorPool = [];
    private static readonly ConcurrentBag<Decompressor> DecompressorPool = [];
    private static readonly ConcurrentBag<ArrayBufferWriter<byte>> BufferWriterPool = [];
    private static int _pooledCompressors;
    private static int _pooledDecompressors;
    private static int _pooledBufferWriters;

    private static readonly HashSet<string> IncompressibleTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/jpeg",
        "image/jpg",
        "image/png",
        "image/gif",
        "image/webp",
        "image/avif",
        "image/heic",
        "application/gzip",
        "application/x-gzip",
        "application/zstd",
        "application/zip",
        "application/x-7z-compressed",
        "application/x-bzip2",
        "application/x-xz",
        "application/x-rar-compressed",
        "application/vnd.rar",
    };

    public static bool AcceptsZstd(StringValues acceptEncoding)
    {
        foreach (var header in acceptEncoding)
        {
            if (header is null)
            {
                continue;
            }

            foreach (var token in header.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var parts = token.Split(';', StringSplitOptions.TrimEntries);
                if (string.Equals(parts[0], Encoding, StringComparison.OrdinalIgnoreCase) && !HasZeroQuality(parts))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static bool HeaderContainsEncoding(IEnumerable<string?> headerValues, string encoding)
    {
        foreach (var value in headerValues)
        {
            if (value is null)
            {
                continue;
            }

            foreach (var token in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (string.Equals(token, encoding, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static WireEncoding ParseContentEncoding(IEnumerable<string?> contentEncoding)
    {
        string? single = null;
        var count = 0;
        foreach (var value in contentEncoding)
        {
            if (value is null)
            {
                continue;
            }

            foreach (var token in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                count++;
                single = token;
            }
        }

        return count switch
        {
            0 => WireEncoding.Identity,
            1 when string.Equals(single, IdentityEncoding, StringComparison.OrdinalIgnoreCase) => WireEncoding.Identity,
            1 when string.Equals(single, Encoding, StringComparison.OrdinalIgnoreCase) => WireEncoding.Zstd,
            1 when string.Equals(single, GzipEncoding, StringComparison.OrdinalIgnoreCase) => WireEncoding.Gzip,
            1 when string.Equals(single, BrotliEncoding, StringComparison.OrdinalIgnoreCase) => WireEncoding.Brotli,
            _ => WireEncoding.Unsupported,
        };
    }

    public static string DescribeEncoding(IEnumerable<string?> contentEncoding) =>
        string.Join(", ", contentEncoding.Where(static value => value is not null));

    public static bool ShouldCompress(long length) => length >= ThresholdBytes;

    public static bool IsIncompressibleContentType(string contentType)
    {
        var mediaType = contentType.Split(';', 2, StringSplitOptions.TrimEntries)[0];
        return IncompressibleTypes.Contains(mediaType)
            || mediaType.StartsWith("video/", StringComparison.OrdinalIgnoreCase)
            || mediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase);
    }

    public static string SniffContentType(ReadOnlySpan<byte> head) => head switch
    {
        [0xFF, 0xD8, 0xFF, ..] => "image/jpeg",
        [0x89, 0x50, 0x4E, 0x47, ..] => "image/png",
        [0x47, 0x49, 0x46, 0x38, ..] => "image/gif",
        [0x52, 0x49, 0x46, 0x46, _, _, _, _, 0x57, 0x45, 0x42, 0x50, ..] => "image/webp",
        [0x52, 0x49, 0x46, 0x46, _, _, _, _, 0x57, 0x41, 0x56, 0x45, ..] => "audio/wav",
        [_, _, _, _, 0x66, 0x74, 0x79, 0x70, ..] => "video/mp4",
        [0x1A, 0x45, 0xDF, 0xA3, ..] => "video/webm",
        [0x4F, 0x67, 0x67, 0x53, ..] => "audio/ogg",
        [0x49, 0x44, 0x33, ..] => "audio/mpeg",
        [0x66, 0x4C, 0x61, 0x43, ..] => "audio/flac",
        [0x1F, 0x8B, ..] => "application/gzip",
        [0x28, 0xB5, 0x2F, 0xFD, ..] => "application/zstd",
        [0x50, 0x4B, 0x03, 0x04, ..] => "application/zip",
        [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, ..] => "application/x-7z-compressed",
        [0x42, 0x5A, 0x68, ..] => "application/x-bzip2",
        [0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00, ..] => "application/x-xz",
        [0x52, 0x61, 0x72, 0x21, ..] => "application/vnd.rar",
        _ => "application/octet-stream",
    };

    public static EncodedReplicationPayload EncodeJson<T>(T value)
    {
        var buffer = RentBufferWriter();
        try
        {
            using (var writer = new Utf8JsonWriter(buffer))
            {
                JsonSerializer.Serialize(writer, value, ServerJson.Options);
            }

            var span = buffer.WrittenSpan;
            var raw = span.ToArray();
            if (TryCompressSmaller(span, out var wire))
            {
                return new EncodedReplicationPayload(raw, wire, Compressed: true);
            }

            return new EncodedReplicationPayload(raw, raw, Compressed: false);
        }
        finally
        {
            ReturnBufferWriter(buffer);
        }
    }

    public static bool TryCompressSmaller(byte[] payload, out byte[] compressed)
    {
        if (TryCompressSmaller(payload.AsSpan(), out compressed))
        {
            return true;
        }

        compressed = payload;
        return false;
    }

    public static bool TryCompressSmaller(ReadOnlySpan<byte> payload, out byte[] compressed)
    {
        if (!ShouldCompress(payload.Length))
        {
            compressed = [];
            return false;
        }

        var maxBound = Compressor.GetCompressBound(payload.Length);
        var rented = ArrayPool<byte>.Shared.Rent(maxBound);
        var compressor = RentCompressor();
        try
        {
            var written = compressor.Wrap(payload, rented);
            if (written >= payload.Length)
            {
                compressed = [];
                return false;
            }

            compressed = rented.AsSpan(0, written).ToArray();
            return true;
        }
        finally
        {
            ReturnCompressor(compressor);
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public static byte[] Compress(ReadOnlySpan<byte> payload)
    {
        var maxBound = Compressor.GetCompressBound(payload.Length);
        var rented = ArrayPool<byte>.Shared.Rent(maxBound);
        var compressor = RentCompressor();
        try
        {
            var written = compressor.Wrap(payload, rented);
            return rented.AsSpan(0, written).ToArray();
        }
        finally
        {
            ReturnCompressor(compressor);
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public static Stream CreateCompressionStream(Stream destination) =>
        new CompressionStream(destination, Level, StreamBufferBytes, leaveOpen: true);

    public static Stream CreateDecompressionStream(Stream source) =>
        SnapshotStreamCodec.CreateBoundedDecompressionStream(source, StreamBufferBytes, leaveOpen: true);

    public static Stream? CreateDecompressionStream(Stream source, WireEncoding encoding) => encoding switch
    {
        WireEncoding.Zstd => CreateDecompressionStream(source),
        WireEncoding.Gzip => new GZipStream(source, CompressionMode.Decompress, leaveOpen: true),
        WireEncoding.Brotli => new BrotliStream(source, CompressionMode.Decompress, leaveOpen: true),
        _ => null,
    };

    public static Stream CreateControlDecompressionStream(Stream source)
    {
        var stream = new DecompressionStream(source, StreamBufferBytes, checkEndOfStream: true, leaveOpen: true);
        stream.SetParameter(ZSTD_dParameter.ZSTD_d_windowLogMax, MaxControlWindowLog);
        return stream;
    }

    private static Stream? CreateControlDecompressionStream(Stream source, WireEncoding encoding) => encoding switch
    {
        WireEncoding.Zstd => CreateControlDecompressionStream(source),
        WireEncoding.Gzip => new GZipStream(source, CompressionMode.Decompress, leaveOpen: true),
        WireEncoding.Brotli => new BrotliStream(source, CompressionMode.Decompress, leaveOpen: true),
        _ => null,
    };

    public static ValueTask<DecodePayloadOutcome> DecodeAsync(
        Stream source,
        bool zstdEncoded,
        long maxDecodedBytes,
        CancellationToken cancellationToken) =>
        DecodeAsync(source, zstdEncoded ? WireEncoding.Zstd : WireEncoding.Identity, maxDecodedBytes, MaxControlWireBytes, cancellationToken);

    public static ValueTask<DecodePayloadOutcome> DecodeAsync(
        Stream source,
        bool zstdEncoded,
        long maxDecodedBytes,
        long maxWireBytes,
        CancellationToken cancellationToken) =>
        DecodeAsync(source, zstdEncoded ? WireEncoding.Zstd : WireEncoding.Identity, maxDecodedBytes, maxWireBytes, cancellationToken);

    public static async ValueTask<DecodePayloadOutcome> DecodeAsync(
        Stream source,
        WireEncoding encoding,
        long maxDecodedBytes,
        long maxWireBytes,
        CancellationToken cancellationToken)
    {
        var compressedEncoding = encoding != WireEncoding.Identity;
        var effectiveWireLimit = compressedEncoding ? Math.Max(maxWireBytes, maxDecodedBytes) : maxDecodedBytes;
        await using var wire = new BoundedReadStream(source, effectiveWireLimit, Timeout.InfiniteTimeSpan, TimeProvider.System);
        if (encoding != WireEncoding.Zstd)
        {
            return await DecodeStreamAsync(wire, wire, encoding, maxDecodedBytes, cancellationToken);
        }

        var maxBufferedWire = Math.Min(effectiveWireLimit, MaxPooledCompressedBytes);
        var rented = ArrayPool<byte>.Shared.Rent(StreamBufferBytes);
        var compressed = RentBufferWriter();
        try
        {
            var exceededFastBuffer = false;
            int read;
            while ((read = await wire.ReadAsync(rented.AsMemory(0, StreamBufferBytes), cancellationToken)) > 0)
            {
                compressed.Write(rented.AsSpan(0, read));
                if (compressed.WrittenCount > maxBufferedWire)
                {
                    exceededFastBuffer = true;
                    break;
                }
            }

            if (wire.State is BoundedReadOverLimit over)
            {
                return new ReplicationBodyTooLarge(over.LimitBytes);
            }

            if (exceededFastBuffer)
            {
                await using var combined = new PrefixReadStream(compressed.WrittenMemory, wire);
                return await DecodeStreamAsync(combined, wire, WireEncoding.Zstd, maxDecodedBytes, cancellationToken);
            }

            var wireBytes = compressed.WrittenCount;
            if (wireBytes == 0)
            {
                return new DecodedPayload(ReadOnlyMemory<byte>.Empty, 0);
            }

            var compressedSpan = compressed.WrittenSpan;
            var frameSize = Decompressor.GetDecompressedSize(compressedSpan);
            if (frameSize != ContentSizeUnknown && frameSize != ContentSizeError)
            {
                var maxEagerForWire = ((ulong)wireBytes * MaxFastPathExpansionRatio) + FastPathExpansionSlackBytes;
                if (frameSize <= (ulong)maxDecodedBytes && frameSize <= MaxFastPathDecodedBytes && frameSize <= maxEagerForWire)
                {
                    var decompressor = RentDecompressor();
                    var returnToPool = true;
                    try
                    {
                        var output = frameSize == 0 ? [] : new byte[(int)frameSize];
                        if (decompressor.TryUnwrap(compressedSpan, output, out var written))
                        {
                            return new DecodedPayload(output.AsMemory(0, written), wireBytes);
                        }
                    }
                    catch (ZstdException ex)
                    {
                        returnToPool = false;
                        decompressor.Dispose();
                        return new ReplicationBodyInvalid($"Invalid zstd payload: {ex.Message}");
                    }
                    finally
                    {
                        if (returnToPool)
                        {
                            ReturnDecompressor(decompressor);
                        }
                    }
                }
            }

            await using var replay = new PrefixReadStream(compressed.WrittenMemory, Stream.Null);
            return await DecodeStreamAsync(replay, wire: null, WireEncoding.Zstd, maxDecodedBytes, cancellationToken);
        }
        finally
        {
            ReturnBufferWriter(compressed);
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static async ValueTask<DecodePayloadOutcome> DecodeStreamAsync(
        Stream source,
        BoundedReadStream? wire,
        WireEncoding encoding,
        long maxDecodedBytes,
        CancellationToken cancellationToken)
    {
        var rented = ArrayPool<byte>.Shared.Rent(StreamBufferBytes);
        try
        {
            await using var counting = new CountingStream(source);
            await using var decoder = CreateControlDecompressionStream(counting, encoding);
            Stream input = decoder ?? counting;
            var buffer = new ArrayBufferWriter<byte>(StreamBufferBytes);
            int read;
            while ((read = await input.ReadAsync(rented.AsMemory(0, StreamBufferBytes), cancellationToken)) > 0)
            {
                if ((long)buffer.WrittenCount + read > maxDecodedBytes)
                {
                    return new ReplicationBodyTooLarge(maxDecodedBytes);
                }

                buffer.Write(rented.AsSpan(0, read));
            }

            if (wire?.State is BoundedReadOverLimit over)
            {
                return new ReplicationBodyTooLarge(over.LimitBytes);
            }

            return new DecodedPayload(buffer.WrittenMemory, counting.BytesRead);
        }
        catch (Exception ex) when (ex is ZstdException or InvalidDataException)
        {
            if (wire?.State is BoundedReadOverLimit over)
            {
                return new ReplicationBodyTooLarge(over.LimitBytes);
            }

            return new ReplicationBodyInvalid($"Invalid compressed payload: {ex.Message}");
        }
        catch (EndOfStreamException ex)
        {
            if (wire?.State is BoundedReadOverLimit over)
            {
                return new ReplicationBodyTooLarge(over.LimitBytes);
            }

            return new ReplicationBodyInvalid($"Truncated compressed payload: {ex.Message}");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public static ValueTask<PushBodyOutcome> ReadPushRequestAsync(
        HttpRequest request,
        ReplicationWireMetrics metrics,
        CancellationToken cancellationToken) =>
        ReadPushRequestAsync(request, metrics, Timeout.InfiniteTimeSpan, TimeProvider.System, cancellationToken);

    public static async ValueTask<PushBodyOutcome> ReadPushRequestAsync(
        HttpRequest request,
        ReplicationWireMetrics metrics,
        TimeSpan idleReadTimeout,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var encoding = ParseContentEncoding(request.Headers.ContentEncoding);
        if (encoding == WireEncoding.Unsupported)
        {
            return new ReplicationEncodingUnsupported(DescribeEncoding(request.Headers.ContentEncoding));
        }

        var decoded = await DecodeRequestBodyAsync(request.Body, encoding, MaxControlBytes, MaxControlWireBytes, idleReadTimeout, timeProvider, cancellationToken);
        return decoded switch
        {
            DecodedPayload payload => ParsePush(payload, metrics),
            ReplicationBodyInvalid invalid => invalid,
            ReplicationBodyTooLarge tooLarge => tooLarge,
        };
    }

    public static async ValueTask<PushBatchBodyOutcome> ReadPushBatchRequestAsync(
        HttpRequest request,
        ReplicationWireMetrics metrics,
        TimeSpan idleReadTimeout,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var encoding = ParseContentEncoding(request.Headers.ContentEncoding);
        if (encoding == WireEncoding.Unsupported)
        {
            return new ReplicationEncodingUnsupported(DescribeEncoding(request.Headers.ContentEncoding));
        }

        var decoded = await DecodeRequestBodyAsync(request.Body, encoding, MaxControlBytes, MaxControlWireBytes, idleReadTimeout, timeProvider, cancellationToken);
        return decoded switch
        {
            DecodedPayload payload => ParsePushBatch(payload, metrics),
            ReplicationBodyInvalid invalid => invalid,
            ReplicationBodyTooLarge tooLarge => tooLarge,
        };
    }

    public static async ValueTask<PullBatchBodyOutcome> ReadPullBatchRequestAsync(
        HttpRequest request,
        ReplicationWireMetrics metrics,
        TimeSpan idleReadTimeout,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var encoding = ParseContentEncoding(request.Headers.ContentEncoding);
        if (encoding == WireEncoding.Unsupported)
        {
            return new ReplicationEncodingUnsupported(DescribeEncoding(request.Headers.ContentEncoding));
        }

        var decoded = await DecodeRequestBodyAsync(request.Body, encoding, MaxControlBytes, MaxControlWireBytes, idleReadTimeout, timeProvider, cancellationToken);
        return decoded switch
        {
            DecodedPayload payload => ParsePullBatch(payload, metrics),
            ReplicationBodyInvalid invalid => invalid,
            ReplicationBodyTooLarge tooLarge => tooLarge,
        };
    }

    private static async ValueTask<DecodePayloadOutcome> DecodeRequestBodyAsync(
        Stream body,
        WireEncoding encoding,
        long maxDecodedBytes,
        long maxWireBytes,
        TimeSpan idleReadTimeout,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        try
        {
            if (idleReadTimeout == Timeout.InfiniteTimeSpan)
            {
                return await DecodeAsync(body, encoding, maxDecodedBytes, maxWireBytes, cancellationToken);
            }

            await using var timed = new BoundedReadStream(body, long.MaxValue, idleReadTimeout, timeProvider);
            return await DecodeAsync(timed, encoding, maxDecodedBytes, maxWireBytes, cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ReplicationBodyInvalid("Request body read timed out.");
        }
    }

    private static PushBodyOutcome ParsePush(DecodedPayload payload, ReplicationWireMetrics metrics)
    {
        metrics.RecordReceived(payload.Body.Length, payload.WireBytes);
        try
        {
            return JsonSerializer.Deserialize<ReplicationPushRequest>(payload.Body.Span, ServerJson.Options) is { } parsed
                ? parsed
                : new ReplicationBodyInvalid("Push body is empty.");
        }
        catch (JsonException ex)
        {
            return new ReplicationBodyInvalid($"Invalid push body: {ex.Message}");
        }
    }

    private static PushBatchBodyOutcome ParsePushBatch(DecodedPayload payload, ReplicationWireMetrics metrics)
    {
        metrics.RecordReceived(payload.Body.Length, payload.WireBytes);
        try
        {
            return JsonSerializer.Deserialize<ReplicationPushBatchRequest>(payload.Body.Span, ServerJson.Options) is { } parsed
                ? parsed
                : new ReplicationBodyInvalid("Push batch body is empty.");
        }
        catch (JsonException ex)
        {
            return new ReplicationBodyInvalid($"Invalid push batch body: {ex.Message}");
        }
    }

    private static PullBatchBodyOutcome ParsePullBatch(DecodedPayload payload, ReplicationWireMetrics metrics)
    {
        metrics.RecordReceived(payload.Body.Length, payload.WireBytes);
        try
        {
            return JsonSerializer.Deserialize<ReplicationPullBatchRequest>(payload.Body.Span, ServerJson.Options) is { } parsed
                ? parsed
                : new ReplicationBodyInvalid("Pull batch body is empty.");
        }
        catch (JsonException ex)
        {
            return new ReplicationBodyInvalid($"Invalid pull batch body: {ex.Message}");
        }
    }

    private static bool HasZeroQuality(string[] parameters)
    {
        for (var i = 1; i < parameters.Length; i++)
        {
            var pair = parameters[i].Split('=', 2, StringSplitOptions.TrimEntries);
            if (pair.Length == 2
                && string.Equals(pair[0], "q", StringComparison.OrdinalIgnoreCase)
                && double.TryParse(pair[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var quality)
                && quality <= 0)
            {
                return true;
            }
        }

        return false;
    }

    private static ArrayBufferWriter<byte> RentBufferWriter()
    {
        if (BufferWriterPool.TryTake(out var pooled))
        {
            Interlocked.Decrement(ref _pooledBufferWriters);
            return pooled;
        }

        return new ArrayBufferWriter<byte>(InitialJsonBufferBytes);
    }

    private static void ReturnBufferWriter(ArrayBufferWriter<byte> writer)
    {
        if (writer.Capacity > MaxRetainedBufferBytes)
        {
            return;
        }

        writer.ResetWrittenCount();
        if (Interlocked.Increment(ref _pooledBufferWriters) <= MaxPooledCompressors)
        {
            BufferWriterPool.Add(writer);
            return;
        }

        Interlocked.Decrement(ref _pooledBufferWriters);
    }

    private static Compressor RentCompressor()
    {
        if (CompressorPool.TryTake(out var pooled))
        {
            Interlocked.Decrement(ref _pooledCompressors);
            return pooled;
        }

        return new Compressor(Level);
    }

    private static void ReturnCompressor(Compressor compressor)
    {
        if (Interlocked.Increment(ref _pooledCompressors) <= MaxPooledCompressors)
        {
            CompressorPool.Add(compressor);
            return;
        }

        Interlocked.Decrement(ref _pooledCompressors);
        compressor.Dispose();
    }

    private static Decompressor RentDecompressor()
    {
        if (DecompressorPool.TryTake(out var pooled))
        {
            Interlocked.Decrement(ref _pooledDecompressors);
            return pooled;
        }

        var decompressor = new Decompressor();
        decompressor.SetParameter(ZSTD_dParameter.ZSTD_d_windowLogMax, MaxControlWindowLog);
        return decompressor;
    }

    private static void ReturnDecompressor(Decompressor decompressor)
    {
        if (Interlocked.Increment(ref _pooledDecompressors) <= MaxPooledCompressors)
        {
            DecompressorPool.Add(decompressor);
            return;
        }

        Interlocked.Decrement(ref _pooledDecompressors);
        decompressor.Dispose();
    }

    private sealed class PrefixReadStream(ReadOnlyMemory<byte> prefix, Stream tail) : Stream
    {
        private int _offset;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_offset < prefix.Length)
            {
                var take = Math.Min(buffer.Length, prefix.Length - _offset);
                prefix.Span.Slice(_offset, take).CopyTo(buffer);
                _offset += take;
                return take;
            }

            return tail.Read(buffer);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset < prefix.Length)
            {
                var take = Math.Min(buffer.Length, prefix.Length - _offset);
                prefix.Span.Slice(_offset, take).CopyTo(buffer.Span);
                _offset += take;
                return ValueTask.FromResult(take);
            }

            return tail.ReadAsync(buffer, cancellationToken);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
