using System.Buffers;
using System.Security.Cryptography;

namespace TerraScale.Server.Infrastructure.ObjectStorage;

public readonly record struct BoundedCopyResult(long SizeBytes, string Sha256);

public static class S3Streams
{
    public const string DefaultContentType = "application/octet-stream";

    public const int BufferBytes = 81920;

    public static async ValueTask<BoundedCopyResult?> CopyBoundedAsync(
        Stream input,
        string destinationPath,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var rented = ArrayPool<byte>.Shared.Rent(BufferBytes);
        try
        {
            await using var output = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferBytes, useAsync: true);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            int read;
            while ((read = await input.ReadAsync(rented.AsMemory(0, BufferBytes), cancellationToken)) > 0)
            {
                if (read > maxBytes - total)
                {
                    return null;
                }

                total += read;

                hash.AppendData(rented, 0, read);
                await output.WriteAsync(rented.AsMemory(0, read), cancellationToken);
            }

            await output.FlushAsync(cancellationToken);
            return new BoundedCopyResult(total, Convert.ToHexStringLower(hash.GetCurrentHash()));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public static async ValueTask<byte[]?> ReadBoundedAsync(Stream input, long maxBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var limit = Math.Min(maxBytes, Array.MaxLength);
        var rented = ArrayPool<byte>.Shared.Rent(BufferBytes);
        try
        {
            var buffer = new ArrayBufferWriter<byte>(Math.Min(BufferBytes, (int)Math.Max(256, limit)));
            int read;
            while ((read = await input.ReadAsync(rented.AsMemory(0, BufferBytes), cancellationToken)) > 0)
            {
                if (read > limit - buffer.WrittenCount)
                {
                    return null;
                }

                buffer.Write(rented.AsSpan(0, read));
            }

            return buffer.WrittenSpan.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public static async ValueTask<string> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferBytes, useAsync: true);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(input, cancellationToken));
    }

    public static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }
    }
}

public sealed class HashingWriteStream(Stream inner) : Stream
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private long _written;

    public long BytesWritten => _written;

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => _written;

    public override long Position
    {
        get => _written;
        set => throw new NotSupportedException();
    }

    public string HashHex() => Convert.ToHexStringLower(_hash.GetCurrentHash());

    public override void Flush() => inner.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        _hash.AppendData(buffer);
        _written += buffer.Length;
        inner.Write(buffer);
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        _hash.AppendData(buffer.Span);
        _written += buffer.Length;
        await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _hash.Dispose();
        }

        base.Dispose(disposing);
    }
}
