using System.Buffers;
using System.Buffers.Text;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using Microsoft.Net.Http.Headers;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

internal static class DirectJson
{
    public const string ContentType = "application/json; charset=utf-8";

    public static readonly JsonWriterOptions WriterOptions = new() { SkipValidation = true };

    private const int InitialBufferCapacity = 4096;
    private const int MaxPooledBufferCapacity = 65_536;
    private const int PipeChunkSize = 65536;

    [ThreadStatic]
    private static ArrayBufferWriter<byte>? s_sharedBuffer;

    [ThreadStatic]
    private static Utf8JsonWriter? s_sharedWriter;

    private static readonly Action<Utf8JsonWriter, StoredDocument> StoredDocumentWriter = WriteStoredDocument;
    private static readonly Action<Utf8JsonWriter, QueryResponse> QueryResponseWriter = WriteQueryResponse;
    private static readonly Func<ArrayBufferWriter<byte>, StoredDocument, bool> StoredDocumentDirectWriter =
        static (buffer, doc) => StoredDocumentJsonConverter.TryWriteDirect(buffer, doc);
    private static readonly Func<ArrayBufferWriter<byte>, QueryResponse, bool> QueryResponseDirectWriter =
        static (buffer, resp) => QueryResponseJsonConverter.TryWriteDirect(buffer, resp, ignoreNull: true);
    private static readonly Func<ArrayBufferWriter<byte>, AggregateResponse, bool> AggregateResponseDirectWriter =
        static (buffer, resp) => AggregateResponseJsonConverter.TryWriteDirect(buffer, resp);
    private static readonly Func<ArrayBufferWriter<byte>, TransactionResponse, bool> TransactionDirectWriter =
        static (buffer, resp) => TransactionResponseJsonConverter.TryWriteDirect(buffer, resp, ignoreNull: true);
    private static readonly Func<ArrayBufferWriter<byte>, TransactionResponse, bool> BulkInsertDirectWriter = TryWriteBulkInsertDirect;
    private static readonly Action<Utf8JsonWriter, AggregateResponse> AggregateResponseWriter = WriteAggregateResponse;
    private static readonly Action<Utf8JsonWriter, TransactionResponse> BulkInsertWriter = WriteBulkInsertResponse;
    private static readonly Action<Utf8JsonWriter, BulkWriteResponse> BulkWriteWriter = WriteBulkWriteResponse;
    private static readonly Action<Utf8JsonWriter, TransactionResponse> TransactionWriter = WriteTransactionResponse;
    private static readonly Action<Utf8JsonWriter, long> CountWriter = WriteCountResponse;
    private static readonly Action<Utf8JsonWriter, string> DeletedWriter = WriteDeletedResponse;

    public static IResult Write<T>(T value, Action<Utf8JsonWriter, T> write) =>
        new DirectJsonResult<T>(value, write, StatusCodes.Status200OK);

    public static IResult Document(StoredDocument document, int statusCode = StatusCodes.Status200OK) =>
        new DirectJsonResult<StoredDocument>(document, StoredDocumentWriter, statusCode, StoredDocumentDirectWriter);

    public static IResult Query(QueryResponse response) =>
        new DirectJsonResult<QueryResponse>(response, QueryResponseWriter, StatusCodes.Status200OK, QueryResponseDirectWriter);

    public static IResult CacheableQuery(QueryResponse response, ServerConfig config, string[] tags) =>
        new CacheableDirectJsonResult<QueryResponse>(response, QueryResponseWriter, config, tags, QueryResponseDirectWriter);

    public static IResult Aggregate(AggregateResponse response) =>
        new DirectJsonResult<AggregateResponse>(response, AggregateResponseWriter, StatusCodes.Status200OK, AggregateResponseDirectWriter);

    public static IResult BulkInsert(TransactionResponse response) =>
        new DirectJsonResult<TransactionResponse>(response, BulkInsertWriter, StatusCodes.Status201Created, BulkInsertDirectWriter);

    public static IResult BulkWrite(BulkWriteResponse response) =>
        new DirectJsonResult<BulkWriteResponse>(response, BulkWriteWriter, StatusCodes.Status200OK);

    public static IResult Transaction(TransactionResponse response) =>
        new DirectJsonResult<TransactionResponse>(response, TransactionWriter, StatusCodes.Status200OK, TransactionDirectWriter);

    public static IResult Count(long count) =>
        new DirectJsonResult<long>(count, CountWriter, StatusCodes.Status200OK);

    public static IResult CacheableCount(long count, ServerConfig config, string[] tags) =>
        new CacheableDirectJsonResult<long>(count, CountWriter, config, tags);

    public static IResult Deleted(string id) =>
        new DirectJsonResult<string>(id, DeletedWriter, StatusCodes.Status200OK);

    public static PooledUtf8Buffer RentAsyncBuffer(int initialCapacity = InitialBufferCapacity) =>
        new(initialCapacity);

    public static IResult RawUtf8(PooledUtf8Buffer buffer, int statusCode = StatusCodes.Status200OK)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        return new RawUtf8Result(buffer, statusCode);
    }

    public static IResult CacheableRawUtf8(PooledUtf8Buffer buffer, ServerConfig config, string[] tags)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        return new CacheableRawUtf8Result(buffer, config, tags);
    }

    public static ValueTask<ReadJsonBodyOutcome> ReadJsonBodyUtf8Async(HttpContext context, CancellationToken cancellationToken)
    {
        var contentType = context.Request.ContentType;
        var fastUtf8 = IsUtf8JsonContentType(contentType);
        if (!fastUtf8 && !context.Request.HasJsonContentType())
        { return ValueTask.FromResult<ReadJsonBodyOutcome>(RequestAuth.ErrorResult(StatusCodes.Status415UnsupportedMediaType, "unsupported_media_type", "Expected a JSON request body.")); }

        if (!fastUtf8)
        {
            var encoding = ResolveEncoding(contentType);
            if (encoding is null) { return ValueTask.FromResult<ReadJsonBodyOutcome>(RequestAuth.ErrorResult(StatusCodes.Status415UnsupportedMediaType, "unsupported_media_type", "The request charset is not supported.")); }
            if (encoding.CodePage != Encoding.UTF8.CodePage) { return ReadTranscodedBodyAsync(context.Request.Body, encoding, cancellationToken); }
        }

        var reader = context.Request.BodyReader;
        var readTask = reader.ReadAsync(cancellationToken);
        if (readTask.IsCompletedSuccessfully)
        {
            var result = readTask.Result;
            return result.IsCompleted ? ValueTask.FromResult(CopyCompletedPipe(reader, result)) : ReadRemainingPipeAsync(reader, result, context.Request.ContentLength, cancellationToken);
        }
        return ReadPipeAsync(reader, context.Request.ContentLength, readTask, cancellationToken);
    }

    internal static bool IsUtf8JsonContentType(string? contentType) =>
        contentType is not null
        && (contentType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
            || contentType.Equals(ContentType, StringComparison.OrdinalIgnoreCase)
            || contentType.Equals("application/json;charset=utf-8", StringComparison.OrdinalIgnoreCase));

    private static Encoding? ResolveEncoding(string? contentType)
    {
        if (!MediaTypeHeaderValue.TryParse(contentType, out var mediaType) || !mediaType.Charset.HasValue) { return Encoding.UTF8; }
        try { return mediaType.Encoding; }
        catch (ArgumentException) { return null; }
    }

    private static ReadJsonBodyOutcome CopyCompletedPipe(PipeReader reader, ReadResult result)
    {
        var buffer = result.Buffer;
        if (buffer.Length == 0) { reader.AdvanceTo(buffer.End); return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "The JSON request body is invalid."); }
        if (buffer.Length > Array.MaxLength) { reader.AdvanceTo(buffer.End); return RequestAuth.ErrorResult(StatusCodes.Status413PayloadTooLarge, "payload_too_large", "Request body is too large."); }
        var totalLen = (int)buffer.Length;
        var rented = ArrayPool<byte>.Shared.Rent(totalLen);
        try { buffer.CopyTo(rented); reader.AdvanceTo(buffer.End); return NormalizeUtf8Body(rented, totalLen); }
        catch { ArrayPool<byte>.Shared.Return(rented); throw; }
    }

    private static async ValueTask<ReadJsonBodyOutcome> ReadPipeAsync(PipeReader reader, long? contentLength, ValueTask<ReadResult> pendingRead, CancellationToken cancellationToken)
    {
        var first = await pendingRead.ConfigureAwait(false);
        return first.IsCompleted ? CopyCompletedPipe(reader, first) : await ReadRemainingPipeAsync(reader, first, contentLength, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<ReadJsonBodyOutcome> ReadRemainingPipeAsync(PipeReader reader, ReadResult result, long? contentLength, CancellationToken cancellationToken)
    {
        var hint = contentLength is > 0 and <= int.MaxValue ? (int)contentLength.Value : 4096;
        var initialCap = Math.Max(hint, result.Buffer.Length > 0 && result.Buffer.Length <= int.MaxValue ? (int)result.Buffer.Length : 4096);
        var rented = ArrayPool<byte>.Shared.Rent(initialCap);
        var written = 0;
        try
        {
            while (true)
            {
                var buffer = result.Buffer;
                if (!buffer.IsEmpty)
                {
                    if (buffer.Length > Array.MaxLength - written) { reader.AdvanceTo(buffer.End); ArrayPool<byte>.Shared.Return(rented); return RequestAuth.ErrorResult(StatusCodes.Status413PayloadTooLarge, "payload_too_large", "Request body is too large."); }
                    var chunkLen = (int)buffer.Length;
                    if (written + chunkLen > rented.Length) { rented = GrowRented(rented, written, written + chunkLen); }
                    buffer.CopyTo(rented.AsSpan(written));
                    written += chunkLen;
                }
                reader.AdvanceTo(buffer.End);
                if (result.IsCompleted) { return NormalizeUtf8Body(rented, written); }
                if (result.IsCanceled) { ArrayPool<byte>.Shared.Return(rented); throw new OperationCanceledException(cancellationToken); }
                result = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch { ArrayPool<byte>.Shared.Return(rented); throw; }
    }

    private static async ValueTask<ReadJsonBodyOutcome> ReadTranscodedBodyAsync(Stream body, Encoding encoding, CancellationToken cancellationToken)
    {
        var rented = ArrayPool<byte>.Shared.Rent(InitialBufferCapacity);
        var written = 0;
        try
        {
            await using var transcoded = Encoding.CreateTranscodingStream(body, encoding, Encoding.UTF8, leaveOpen: true);
            while (true)
            {
                if (written == rented.Length) { rented = GrowRented(rented, written, checked(written * 2)); }
                var read = await transcoded.ReadAsync(rented.AsMemory(written, rented.Length - written), cancellationToken).ConfigureAwait(false);
                if (read == 0) { return NormalizeUtf8Body(rented, written); }
                written += read;
            }
        }
        catch (Exception ex) when (ex is DecoderFallbackException or ArgumentException)
        { ArrayPool<byte>.Shared.Return(rented); return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "The request body is not valid for its declared charset."); }
        catch { ArrayPool<byte>.Shared.Return(rented); throw; }
    }

    private static byte[] GrowRented(byte[] current, int written, int minRequired)
    {
        var nextCap = current.Length <= int.MaxValue / 2 ? Math.Max(minRequired, current.Length * 2) : minRequired;
        var next = ArrayPool<byte>.Shared.Rent(nextCap);
        if (written > 0) { current.AsSpan(0, written).CopyTo(next); }
        ArrayPool<byte>.Shared.Return(current);
        return next;
    }

    private static ReadJsonBodyOutcome NormalizeUtf8Body(byte[] rented, int written)
    {
        var offset = 0;
        if (written >= 3 && rented[0] == 0xEF && rented[1] == 0xBB && rented[2] == 0xBF) { offset = 3; written -= 3; }
        if (written == 0) { ArrayPool<byte>.Shared.Return(rented); return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "The JSON request body is invalid."); }
        return new PooledUtf8Body(rented, offset, written);
    }

    private static bool TryWriteBulkInsertDirect(ArrayBufferWriter<byte> buffer, TransactionResponse resp)
    {
        if (resp?.Results is not { } results) { return false; }
        var prefix = "{\"items\":["u8;
        prefix.CopyTo(buffer.GetSpan(prefix.Length));
        buffer.Advance(prefix.Length);
        var count = 0;
        for (var i = 0; i < results.Count; i++)
        {
            if (results[i]?.Document is not { } doc) { continue; }
            if (count > 0) { buffer.GetSpan(1)[0] = (byte)','; buffer.Advance(1); }
            if (!StoredDocumentJsonConverter.TryWriteDirect(buffer, doc)) { buffer.ResetWrittenCount(); return false; }
            count++;
        }
        var tail = "],\"count\":"u8;
        var span = buffer.GetSpan(tail.Length + 12);
        tail.CopyTo(span);
        var pos = tail.Length;
        if (!Utf8Formatter.TryFormat(count, span[pos..], out var countBytes)) { buffer.ResetWrittenCount(); return false; }
        pos += countBytes;
        span[pos++] = (byte)'}';
        buffer.Advance(pos);
        return true;
    }

    public static void WriteStoredDocument(Utf8JsonWriter writer, StoredDocument doc)
    {
        writer.WriteStartObject();
        if (doc.Id is not null)
        {
            writer.WriteString("id"u8, doc.Id);
        }

        writer.WriteString("createdAt"u8, doc.CreatedAt);
        writer.WriteString("updatedAt"u8, doc.UpdatedAt);
        if (doc.Data is not null)
        {
            writer.WritePropertyName("data"u8);
            WriteObjectMap(writer, doc.Data);
        }

        writer.WriteEndObject();
    }

    public static void WriteObjectMap(Utf8JsonWriter writer, IReadOnlyDictionary<string, JsonElement> data)
    {
        if (data is Dictionary<string, JsonElement> dict)
        {
            writer.WriteStartObject();
            foreach (var kvp in dict)
            {
                writer.WritePropertyName(kvp.Key);
                kvp.Value.WriteTo(writer);
            }

            writer.WriteEndObject();
            return;
        }

        StoredDocumentJsonConverter.WriteData(writer, data);
    }

    public static void WriteQueryResponse(Utf8JsonWriter writer, QueryResponse resp)
    {
        writer.WriteStartObject();
        if (resp.Items is not null)
        {
            writer.WriteStartArray("items"u8);
            var items = resp.Items;
            for (var i = 0; i < items.Count; i++)
            {
                WriteStoredDocument(writer, items[i]);
            }

            writer.WriteEndArray();
        }

        writer.WriteNumber("total"u8, resp.Total);
        writer.WriteNumber("limit"u8, resp.Limit);
        writer.WriteNumber("offset"u8, resp.Offset);
        if (resp.NextCursor is not null)
        {
            writer.WriteString("nextCursor"u8, resp.NextCursor);
        }

        writer.WriteEndObject();
    }

    public static void WriteAggregateResponse(Utf8JsonWriter writer, AggregateResponse resp)
    {
        writer.WriteStartObject();
        if (resp.Rows is not null)
        {
            writer.WriteStartArray("rows"u8);
            var rows = resp.Rows;
            for (var i = 0; i < rows.Count; i++)
            {
                if (rows[i] is { } row)
                {
                    WriteObjectMap(writer, row);
                }
                else
                {
                    writer.WriteNullValue();
                }
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    public static void WriteBulkInsertResponse(Utf8JsonWriter writer, TransactionResponse resp)
    {
        writer.WriteStartObject();
        writer.WriteStartArray("items"u8);
        var count = 0;
        var results = resp.Results;
        for (var i = 0; i < results.Count; i++)
        {
            if (results[i].Document is { } doc)
            {
                WriteStoredDocument(writer, doc);
                count++;
            }
        }

        writer.WriteEndArray();
        writer.WriteNumber("count"u8, count);
        writer.WriteEndObject();
    }

    public static void WriteBulkWriteResponse(Utf8JsonWriter writer, BulkWriteResponse resp)
    {
        writer.WriteStartObject();
        writer.WriteNumber("matched"u8, resp.Matched);
        writer.WriteNumber("affected"u8, resp.Affected);
        if (resp.Ids is not null)
        {
            writer.WriteStartArray("ids"u8);
            var ids = resp.Ids;
            for (var i = 0; i < ids.Count; i++)
            {
                writer.WriteStringValue(ids[i]);
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    public static void WriteTransactionResponse(Utf8JsonWriter writer, TransactionResponse resp)
    {
        writer.WriteStartObject();
        if (resp.Results is not null)
        {
            writer.WriteStartArray("results"u8);
            var results = resp.Results;
            for (var i = 0; i < results.Count; i++)
            {
                WriteTransactionItem(writer, results[i]);
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    public static void WriteCountResponse(Utf8JsonWriter writer, long count)
    {
        writer.WriteStartObject();
        writer.WriteNumber("count"u8, count);
        writer.WriteEndObject();
    }

    public static void WriteDeletedResponse(Utf8JsonWriter writer, string id)
    {
        writer.WriteStartObject();
        if (id is not null)
        {
            writer.WriteString("id"u8, id);
        }

        writer.WriteBoolean("deleted"u8, true);
        writer.WriteEndObject();
    }

    private static void WriteTransactionItem(Utf8JsonWriter writer, TransactionResultItem item)
    {
        writer.WriteStartObject();
        writer.WriteString("op"u8, FormatOpKind(item.Op));
        if (item.Collection is not null)
        {
            writer.WriteString("collection"u8, item.Collection);
        }

        if (item.Id is not null)
        {
            writer.WriteString("id"u8, item.Id);
        }

        if (item.Missing)
        {
            writer.WriteBoolean("missing"u8, true);
        }

        if (item.UpdatedAt is { } version)
        {
            writer.WriteString("updatedAt"u8, version);
        }

        if (item.Document is { } doc)
        {
            writer.WritePropertyName("document"u8);
            WriteStoredDocument(writer, doc);
        }

        writer.WriteEndObject();
    }

    private static ReadOnlySpan<byte> FormatOpKind(TransactionOpKind op) => op switch
    {
        TransactionOpKind.Create => "Create"u8,
        TransactionOpKind.Update => "Update"u8,
        TransactionOpKind.Upsert => "Upsert"u8,
        TransactionOpKind.Delete => "Delete"u8,
        TransactionOpKind.Enqueue => "Enqueue"u8,
        TransactionOpKind.Ack => "Ack"u8,
        TransactionOpKind.Publish => "Publish"u8,
        TransactionOpKind.Check => "Check"u8,
        _ => throw new ArgumentOutOfRangeException(nameof(op), op, "Unknown transaction op kind."),
    };

    private static ArrayBufferWriter<byte> RentBuffer()
    {
        var buffer = s_sharedBuffer;
        if (buffer is not null)
        {
            s_sharedBuffer = null;
            buffer.ResetWrittenCount();
            return buffer;
        }

        return new ArrayBufferWriter<byte>(InitialBufferCapacity);
    }

    private static void ReturnBuffer(ArrayBufferWriter<byte> buffer)
    {
        buffer.ResetWrittenCount();
        if (buffer.Capacity <= MaxPooledBufferCapacity)
        {
            s_sharedBuffer = buffer;
        }
    }

    private static Utf8JsonWriter RentWriter(ArrayBufferWriter<byte> buffer)
    {
        var writer = s_sharedWriter;
        if (writer is not null)
        {
            s_sharedWriter = null;
            writer.Reset(buffer);
            return writer;
        }

        return new Utf8JsonWriter(buffer, WriterOptions);
    }

    private static void ReturnWriter(Utf8JsonWriter writer)
    {
        writer.Reset();
        s_sharedWriter = writer;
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

    private static void WriteToBuffer<T>(
        ArrayBufferWriter<byte> buffer,
        T value,
        Action<Utf8JsonWriter, T> write,
        Func<ArrayBufferWriter<byte>, T, bool>? tryDirect)
    {
        if (tryDirect is not null && tryDirect(buffer, value))
        {
            return;
        }

        var writer = RentWriter(buffer);
        try
        {
            write(writer, value);
            writer.Flush();
        }
        finally
        {
            ReturnWriter(writer);
        }
    }

    private static Task WriteResponseAndFlushAsync(HttpContext httpContext, ReadOnlySpan<byte> written, int statusCode)
    {
        var response = httpContext.Response;
        response.StatusCode = statusCode;
        response.ContentType = ContentType;
        response.ContentLength = written.Length;
        var pipe = response.BodyWriter;
        CopyToPipe(pipe, written);
        var flush = pipe.FlushAsync(httpContext.RequestAborted);
        return flush.IsCompletedSuccessfully ? Task.CompletedTask : AwaitFlushAsync(flush);
    }

    private static Task WriteCacheableAndFlushAsync(
        HttpContext httpContext,
        ReadOnlySpan<byte> written,
        ServerConfig config,
        string[] tags)
    {
        var etag = ReadCacheHeaders.ComputeWeakEtag(written);
        var response = httpContext.Response;
        ReadCacheHeaders.ApplyCacheableRead(response, config.ReadCdnTtlSeconds, config.ReadCdnSwrSeconds, etag, tags);
        if (ReadCacheHeaders.MatchesIfNoneMatch(httpContext.Request, etag))
        {
            response.StatusCode = StatusCodes.Status304NotModified;
            return Task.CompletedTask;
        }

        return WriteResponseAndFlushAsync(httpContext, written, StatusCodes.Status200OK);
    }

    private static async Task AwaitFlushAsync(ValueTask<FlushResult> flush) => await flush;

    private sealed class DirectJsonResult<T>(
        T value,
        Action<Utf8JsonWriter, T> write,
        int statusCode,
        Func<ArrayBufferWriter<byte>, T, bool>? tryDirect = null) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            ArgumentNullException.ThrowIfNull(httpContext);
            var buffer = RentBuffer();
            try
            {
                WriteToBuffer(buffer, value, write, tryDirect);
                return WriteResponseAndFlushAsync(httpContext, buffer.WrittenSpan, statusCode);
            }
            finally
            {
                ReturnBuffer(buffer);
            }
        }
    }

    private sealed class CacheableDirectJsonResult<T>(
        T value,
        Action<Utf8JsonWriter, T> write,
        ServerConfig config,
        string[] tags,
        Func<ArrayBufferWriter<byte>, T, bool>? tryDirect = null) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            ArgumentNullException.ThrowIfNull(httpContext);
            var buffer = RentBuffer();
            try
            {
                WriteToBuffer(buffer, value, write, tryDirect);
                return WriteCacheableAndFlushAsync(httpContext, buffer.WrittenSpan, config, tags);
            }
            finally
            {
                ReturnBuffer(buffer);
            }
        }
    }

    private sealed class RawUtf8Result(PooledUtf8Buffer buffer, int statusCode) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            try
            {
                ArgumentNullException.ThrowIfNull(httpContext);
                return WriteResponseAndFlushAsync(httpContext, buffer.WrittenSpan, statusCode);
            }
            finally
            {
                buffer.Dispose();
            }
        }
    }

    private sealed class CacheableRawUtf8Result(PooledUtf8Buffer buffer, ServerConfig config, string[] tags) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            try
            {
                ArgumentNullException.ThrowIfNull(httpContext);
                return WriteCacheableAndFlushAsync(httpContext, buffer.WrittenSpan, config, tags);
            }
            finally
            {
                buffer.Dispose();
            }
        }
    }
}

internal readonly struct PooledUtf8Body(byte[]? rented, int offset, int length) : IDisposable
{
    public ReadOnlyMemory<byte> Memory => rented is null ? ReadOnlyMemory<byte>.Empty : rented.AsMemory(offset, length);

    public ReadOnlySpan<byte> Span => rented is null ? ReadOnlySpan<byte>.Empty : rented.AsSpan(offset, length);

    public void Dispose()
    {
        if (rented is not null)
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }
}

internal readonly union ReadJsonBodyOutcome(PooledUtf8Body, IResult);

internal sealed class PooledUtf8Buffer(int initialCapacity = 4096) : IBufferWriter<byte>, IDisposable
{
    private readonly int _initialCapacity = initialCapacity > 0 ? initialCapacity : 4096;
    private byte[]? _buffer;
    private int _written;
    private bool _disposed;

    public ReadOnlySpan<byte> WrittenSpan
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _buffer is null ? [] : _buffer.AsSpan(0, _written);
        }
    }

    public int WrittenCount => _written;

    public void Advance(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (count == 0)
        {
            return;
        }

        if (_buffer is null || _written > _buffer.Length - count)
        {
            throw new InvalidOperationException("Cannot advance past the end of the buffer.");
        }

        _written += count;
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        var buffer = EnsureCapacity(sizeHint);
        return buffer.AsMemory(_written);
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        var buffer = EnsureCapacity(sizeHint);
        return buffer.AsSpan(_written);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        var buffer = _buffer;
        _buffer = null;
        _written = 0;
        if (buffer is not null)
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private byte[] EnsureCapacity(int sizeHint)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);
        if (sizeHint == 0)
        {
            sizeHint = 1;
        }

        if (_buffer is null)
        {
            _buffer = ArrayPool<byte>.Shared.Rent(Math.Max(sizeHint, _initialCapacity));
            return _buffer;
        }

        if (_buffer.Length - _written >= sizeHint)
        {
            return _buffer;
        }

        var required = checked(_written + sizeHint);
        var nextSize = _buffer.Length <= int.MaxValue / 2 ? Math.Max(required, _buffer.Length * 2) : required;
        var next = ArrayPool<byte>.Shared.Rent(nextSize);
        if (_written > 0)
        {
            _buffer.AsSpan(0, _written).CopyTo(next);
        }

        ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = next;
        return next;
    }
}
