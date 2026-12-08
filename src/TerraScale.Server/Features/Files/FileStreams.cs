using System.Buffers;
using System.Globalization;
using System.IO.Pipelines;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http.Features;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Storage;

namespace TerraScale.Server.Features.Files;

internal sealed class PrependedStream(byte[] prefix, Stream inner, bool leaveOpen = false) : Stream
{
    private readonly byte[] _prefix = prefix ?? throw new ArgumentNullException(nameof(prefix));
    private readonly Stream _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    private int _prefixOffset;
    private long _position;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (buffer.Length == 0)
        {
            return 0;
        }

        if (_prefixOffset < _prefix.Length)
        {
            var take = Math.Min(buffer.Length, _prefix.Length - _prefixOffset);
            _prefix.AsSpan(_prefixOffset, take).CopyTo(buffer);
            _prefixOffset += take;
            _position += take;
            return take;
        }

        var read = _inner.Read(buffer);
        _position += read;
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.Length == 0)
        {
            return 0;
        }

        if (_prefixOffset < _prefix.Length)
        {
            var take = Math.Min(buffer.Length, _prefix.Length - _prefixOffset);
            _prefix.AsSpan(_prefixOffset, take).CopyTo(buffer.Span);
            _prefixOffset += take;
            _position += take;
            return take;
        }

        var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        _position += read;
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !leaveOpen)
        {
            _inner.Dispose();
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        try
        {
            if (!leaveOpen)
            {
                await _inner.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}

internal sealed class CacheTeeStream : Stream
{
    private readonly Stream _inner;
    private readonly FileCatalogStore _catalog;
    private readonly string _blobId;
    private readonly string _storageKey;
    private readonly string _finalPath;
    private readonly string _tempPath;
    private readonly long _expectedLength;
    private readonly string _expectedSha256;
    private readonly Action<long>? _onCached;
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private FileStream? _tempStream;
    private long _bytesWritten;
    private bool _cacheBroken;
    private bool _committed;
    private bool _disposed;

    public CacheTeeStream(
        Stream inner,
        FileCatalogStore catalog,
        string cacheDirectory,
        string blobId,
        string storageKey,
        long expectedLength,
        string expectedSha256,
        TimeProvider timeProvider,
        Action<long>? onCached = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentException.ThrowIfNullOrEmpty(cacheDirectory);
        ArgumentException.ThrowIfNullOrEmpty(blobId);
        ArgumentException.ThrowIfNullOrEmpty(storageKey);
        ArgumentException.ThrowIfNullOrEmpty(expectedSha256);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _inner = inner;
        _catalog = catalog;
        _blobId = blobId;
        _storageKey = storageKey;
        _expectedLength = expectedLength;
        _expectedSha256 = expectedSha256;
        _onCached = onCached;
        var shard = blobId.Length >= 2 ? blobId[^2..] : "00";
        _finalPath = Path.Combine(cacheDirectory, shard, blobId);
        _tempPath = Path.Combine(cacheDirectory, ".tmp", $"{blobId}.{Ulid.NewUlid(timeProvider.GetUtcNow())}.tmp");
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => _bytesWritten;
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (buffer.Length == 0)
        {
            return 0;
        }

        var read = _inner.Read(buffer);
        if (read > 0)
        {
            WriteToCacheSync(buffer[..read]);
            return read;
        }

        TryCommitSync();
        return 0;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.Length == 0)
        {
            return 0;
        }

        var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        if (read > 0)
        {
            await WriteToCacheAsync(buffer[..read], cancellationToken).ConfigureAwait(false);
            return read;
        }

        await TryCommitAsync().ConfigureAwait(false);
        return 0;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            _disposed = true;
            if (disposing)
            {
                AbandonTempSync();
                _hash.Dispose();
            }
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        try
        {
            if (!_disposed)
            {
                _disposed = true;
                await AbandonTempAsync().ConfigureAwait(false);
                _hash.Dispose();
            }
        }
        finally
        {
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }

    private FileStream? EnsureTempStream()
    {
        if (_cacheBroken || _committed)
        {
            return null;
        }

        if (_tempStream is not null)
        {
            return _tempStream;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_tempPath) ?? ".");
            _tempStream = new FileStream(
                _tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                StorageStreams.BufferBytes,
                FileOptions.Asynchronous);
            return _tempStream;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _cacheBroken = true;
            StorageStreams.DeleteQuietly(_tempPath);
            return null;
        }
    }

    private void WriteToCacheSync(ReadOnlySpan<byte> chunk)
    {
        if (_cacheBroken || _committed)
        {
            return;
        }

        if (chunk.Length > _expectedLength - _bytesWritten)
        {
            _cacheBroken = true;
            AbandonTempSync();
            return;
        }

        var stream = EnsureTempStream();
        if (stream is null)
        {
            return;
        }

        try
        {
            stream.Write(chunk);
            _hash.AppendData(chunk);
            _bytesWritten += chunk.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _cacheBroken = true;
            AbandonTempSync();
        }
    }

    private async ValueTask WriteToCacheAsync(ReadOnlyMemory<byte> chunk, CancellationToken cancellationToken)
    {
        if (_cacheBroken || _committed)
        {
            return;
        }

        if (chunk.Length > _expectedLength - _bytesWritten)
        {
            _cacheBroken = true;
            await AbandonTempAsync().ConfigureAwait(false);
            return;
        }

        var stream = EnsureTempStream();
        if (stream is null)
        {
            return;
        }

        try
        {
            await stream.WriteAsync(chunk, cancellationToken).ConfigureAwait(false);
            _hash.AppendData(chunk.Span);
            _bytesWritten += chunk.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            _cacheBroken = true;
            await AbandonTempAsync().ConfigureAwait(false);
        }
    }

    private void TryCommitSync()
    {
        if (_cacheBroken || _committed || _tempStream is null || _bytesWritten != _expectedLength)
        {
            AbandonTempSync();
            return;
        }

        try
        {
            var actualSha256 = Convert.ToHexStringLower(_hash.GetCurrentHash());
            if (!string.Equals(actualSha256, _expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                _cacheBroken = true;
                CleanupFailedCommitSync();
                return;
            }

            _tempStream.Flush(flushToDisk: true);
            _tempStream.Dispose();
            _tempStream = null;
            Directory.CreateDirectory(Path.GetDirectoryName(_finalPath) ?? ".");
            File.Move(_tempPath, _finalPath, overwrite: true);
            var recorded = _catalog.RecordCachedBlobAsync(_blobId, _storageKey, _finalPath, _expectedLength, CancellationToken.None)
                .AsTask()
                .GetAwaiter()
                .GetResult();
            var ok = recorded switch
            {
                bool value => value,
                FileCatalogStorageError => false,
            };
            if (ok)
            {
                _committed = true;
                _onCached?.Invoke(_expectedLength);
                return;
            }

            _cacheBroken = true;
            CleanupFailedCommitSync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _cacheBroken = true;
            CleanupFailedCommitSync();
        }
    }

    private async ValueTask TryCommitAsync()
    {
        if (_cacheBroken || _committed || _tempStream is null || _bytesWritten != _expectedLength)
        {
            await AbandonTempAsync().ConfigureAwait(false);
            return;
        }

        try
        {
            var actualSha256 = Convert.ToHexStringLower(_hash.GetCurrentHash());
            if (!string.Equals(actualSha256, _expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                _cacheBroken = true;
                await CleanupFailedCommitAsync().ConfigureAwait(false);
                return;
            }

            _tempStream.Flush(flushToDisk: true);
            await _tempStream.DisposeAsync().ConfigureAwait(false);
            _tempStream = null;
            Directory.CreateDirectory(Path.GetDirectoryName(_finalPath) ?? ".");
            File.Move(_tempPath, _finalPath, overwrite: true);
            var recorded = await _catalog.RecordCachedBlobAsync(_blobId, _storageKey, _finalPath, _expectedLength, CancellationToken.None)
                .ConfigureAwait(false);
            var ok = recorded switch
            {
                bool value => value,
                FileCatalogStorageError => false,
            };
            if (ok)
            {
                _committed = true;
                _onCached?.Invoke(_expectedLength);
                return;
            }

            _cacheBroken = true;
            await CleanupFailedCommitAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _cacheBroken = true;
            await CleanupFailedCommitAsync().ConfigureAwait(false);
        }
    }

    private void CleanupFailedCommitSync()
    {
        AbandonTempSync();
        StorageStreams.DeleteQuietly(_tempPath);
        StorageStreams.DeleteQuietly(_finalPath);
    }

    private async ValueTask CleanupFailedCommitAsync()
    {
        await AbandonTempAsync().ConfigureAwait(false);
        StorageStreams.DeleteQuietly(_tempPath);
        StorageStreams.DeleteQuietly(_finalPath);
    }

    private void AbandonTempSync()
    {
        if (_tempStream is not null)
        {
            try
            {
                _tempStream.Dispose();
            }
            catch (IOException)
            {
            }

            _tempStream = null;
        }

        if (!_committed)
        {
            StorageStreams.DeleteQuietly(_tempPath);
        }
    }

    private async ValueTask AbandonTempAsync()
    {
        if (_tempStream is not null)
        {
            try
            {
                await _tempStream.DisposeAsync().ConfigureAwait(false);
            }
            catch (IOException)
            {
            }

            _tempStream = null;
        }

        if (!_committed)
        {
            StorageStreams.DeleteQuietly(_tempPath);
        }
    }
}

internal static class LocalFileResponseWriter
{
    private const long DirectReadMaxBytes = 2L * 1024 * 1024;
    private const int DirectReadChunkBytes = 131_072;
    private const int PipeChunkSize = 4096;

    internal static Task WriteAsync(
        HttpContext httpContext,
        string localPath,
        long offset,
        long length,
        CancellationToken cancellationToken)
    {
        if (length <= 0)
        {
            return Task.CompletedTask;
        }

        if (length > DirectReadMaxBytes)
        {
            return httpContext.Response.SendFileAsync(localPath, offset, length, cancellationToken);
        }

        if (length <= DirectReadChunkBytes)
        {
            return WriteSingleChunkAsync(httpContext, localPath, offset, (int)length, cancellationToken);
        }

        return WriteMultiChunkAsync(httpContext, localPath, offset, length, cancellationToken);
    }

    private static Task WriteSingleChunkAsync(
        HttpContext httpContext,
        string localPath,
        long offset,
        int length,
        CancellationToken cancellationToken)
    {
        var writer = httpContext.Response.BodyWriter;
        var rented = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            using var handle = File.OpenHandle(
                localPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read | FileShare.Delete,
                FileOptions.SequentialScan);
            var remaining = length;
            var fileOffset = offset;
            while (remaining > 0)
            {
                var read = RandomAccess.Read(handle, rented.AsSpan(0, remaining), fileOffset);
                if (read <= 0)
                {
                    break;
                }

                CopyToPipe(writer, rented.AsSpan(0, read));
                fileOffset += read;
                remaining -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }

        var flush = writer.FlushAsync(cancellationToken);
        return flush.IsCompletedSuccessfully ? Task.CompletedTask : AwaitFlushAsync(flush);
    }

    private static async Task WriteMultiChunkAsync(
        HttpContext httpContext,
        string localPath,
        long offset,
        long length,
        CancellationToken cancellationToken)
    {
        httpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        var writer = httpContext.Response.BodyWriter;
        var rented = ArrayPool<byte>.Shared.Rent(DirectReadChunkBytes);
        try
        {
            using var handle = File.OpenHandle(
                localPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read | FileShare.Delete,
                FileOptions.SequentialScan);
            var remaining = length;
            var fileOffset = offset;
            while (remaining > 0)
            {
                var toRead = (int)Math.Min(remaining, DirectReadChunkBytes);
                var read = RandomAccess.Read(handle, rented.AsSpan(0, toRead), fileOffset);
                if (read <= 0)
                {
                    break;
                }

                CopyToPipe(writer, rented.AsSpan(0, read));
                fileOffset += read;
                remaining -= read;
                var flush = writer.FlushAsync(cancellationToken);
                var flushed = flush.IsCompletedSuccessfully ? flush.Result : await flush;
                if (flushed.IsCanceled || flushed.IsCompleted)
                {
                    break;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static void CopyToPipe(PipeWriter writer, ReadOnlySpan<byte> source)
    {
        while (!source.IsEmpty)
        {
            var dest = writer.GetSpan(Math.Min(source.Length, PipeChunkSize));
            var toCopy = Math.Min(source.Length, dest.Length);
            source[..toCopy].CopyTo(dest);
            writer.Advance(toCopy);
            source = source[toCopy..];
        }
    }

    private static async Task AwaitFlushAsync(ValueTask<FlushResult> flush) => await flush;
}

internal sealed class StreamingObjectResult(FileDownloadStream download, ObjectInfo info, string contentType) : IResult
{
    public Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        if (download.LocalFilePath is { } localPath)
        {
            ApplyHeaders(httpContext);
            if (HttpMethods.IsHead(httpContext.Request.Method) || download.ContentLength <= 0)
            {
                return Task.CompletedTask;
            }

            return LocalFileResponseWriter.WriteAsync(
                httpContext,
                localPath,
                download.Offset,
                download.ContentLength,
                httpContext.RequestAborted);
        }

        return ExecuteStreamAsync(httpContext);
    }

    private async Task ExecuteStreamAsync(HttpContext httpContext)
    {
        await using (download)
        {
            ApplyHeaders(httpContext);
            if (!HttpMethods.IsHead(httpContext.Request.Method))
            {
                await download.Content.CopyToAsync(httpContext.Response.Body, StorageStreams.BufferBytes, httpContext.RequestAborted);
            }
        }
    }

    private void ApplyHeaders(HttpContext httpContext)
    {
        var response = httpContext.Response;
        response.StatusCode = download.IsPartial ? StatusCodes.Status206PartialContent : StatusCodes.Status200OK;
        response.ContentType = contentType;
        response.Headers.ContentLength = download.ContentLength;
        response.Headers.AcceptRanges = "bytes";
        if (download.IsPartial && download.ContentRange is { } cr)
        {
            response.Headers.ContentRange = string.Create(
                CultureInfo.InvariantCulture,
                $"bytes {cr.Start}-{cr.End}/{cr.TotalLength}");
        }

        ObjectHttp.SetValidators(response, info);
        ObjectHttp.SetSecurityHeaders(response, info, contentType, httpContext.Request);
        if (contentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
        {
            response.Headers.XFrameOptions = "DENY";
            response.Headers.ContentSecurityPolicy = "sandbox; frame-ancestors 'none'";
        }
    }
}
