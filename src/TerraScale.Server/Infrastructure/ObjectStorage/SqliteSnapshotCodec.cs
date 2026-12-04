using System.Buffers;
using System.Security.Cryptography;
using ZstdSharp;
using ZstdSharp.Unsafe;

namespace TerraScale.Server.Infrastructure.ObjectStorage;

public readonly record struct CompressedSnapshotInfo(
    string Path,
    long RawBytes,
    long CompressedBytes,
    string RawSha256,
    string CompressedSha256);

public readonly record struct SnapshotCodecError(string Reason);

public readonly union CompressSnapshotOutcome(CompressedSnapshotInfo, SnapshotCodecError);

public readonly record struct DecompressedSnapshotInfo(string Path, long RawBytes, string RawSha256);

public readonly record struct SnapshotCorrupt(string Reason);

public readonly union DecompressSnapshotOutcome(DecompressedSnapshotInfo, SnapshotCorrupt);

public sealed class SqliteSnapshotCodec
{
    public const int Level = 1;

    public const string CodecName = "zstd-1";

    public const int MagicLength = 16;

    public const int MaxWindowLog = 27;

    private const int BufferBytes = 81920;

    private readonly TimeProvider _timeProvider;

    public SqliteSnapshotCodec(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
    }

    public static DecompressionStream CreateBoundedDecompressionStream(Stream input, int bufferBytes, bool leaveOpen)
    {
        ArgumentNullException.ThrowIfNull(input);
        var stream = new DecompressionStream(input, bufferBytes, checkEndOfStream: true, leaveOpen: leaveOpen);
        stream.SetParameter(ZSTD_dParameter.ZSTD_d_windowLogMax, MaxWindowLog);
        return stream;
    }

    public static ReadOnlySpan<byte> SqliteMagic => "SQLite format 3\0"u8;

    public async ValueTask<CompressSnapshotOutcome> CompressFileAsync(
        string rawPath,
        string zstPath,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(rawPath);
        ArgumentException.ThrowIfNullOrEmpty(zstPath);
        var destination = Path.GetFullPath(zstPath);
        var tempPath = $"{destination}.{Ulid.NewUlid(_timeProvider.GetUtcNow())}.tmp";
        var rented = ArrayPool<byte>.Shared.Rent(BufferBytes);
        try
        {
            if (!File.Exists(rawPath))
            {
                return new SnapshotCodecError($"Snapshot source '{rawPath}' does not exist.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination) ?? ".");
            long rawBytes = 0;
            long compressedBytes;
            string rawSha;
            string compressedSha;
            await using (var input = new FileStream(rawPath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferBytes, useAsync: true))
            await using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferBytes, useAsync: true))
            await using (var hashingOutput = new HashingWriteStream(output))
            using (var rawHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                await using (var compressor = new CompressionStream(hashingOutput, Level, BufferBytes, leaveOpen: true))
                {
                    int read;
                    while ((read = await input.ReadAsync(rented.AsMemory(0, BufferBytes), cancellationToken)) > 0)
                    {
                        if (rawBytes < MagicLength && !MagicPrefixMatches(rented.AsSpan(0, read), rawBytes))
                        {
                            return new SnapshotCodecError("Snapshot source is not a SQLite database.");
                        }

                        rawHash.AppendData(rented, 0, read);
                        await compressor.WriteAsync(rented.AsMemory(0, read), cancellationToken);
                        rawBytes += read;
                    }
                }

                if (rawBytes < MagicLength)
                {
                    return new SnapshotCodecError("Snapshot source is shorter than the SQLite header.");
                }

                await hashingOutput.FlushAsync(cancellationToken);
                output.Flush(flushToDisk: true);
                compressedBytes = hashingOutput.BytesWritten;
                compressedSha = hashingOutput.HashHex();
                rawSha = Convert.ToHexStringLower(rawHash.GetCurrentHash());
            }

            File.Move(tempPath, destination, overwrite: true);
            return new CompressedSnapshotInfo(destination, rawBytes, compressedBytes, rawSha, compressedSha);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ZstdException)
        {
            return new SnapshotCodecError(ex.Message);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
            S3Streams.DeleteQuietly(tempPath);
        }
    }

    public async ValueTask<DecompressSnapshotOutcome> DecompressAndVerifyAsync(
        string zstPath,
        string destPath,
        string? expectedRawSha256,
        long maxRawBytes,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(zstPath);
        ArgumentException.ThrowIfNullOrEmpty(destPath);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRawBytes);
        var destination = Path.GetFullPath(destPath);
        var tempPath = $"{destination}.{Ulid.NewUlid(_timeProvider.GetUtcNow())}.tmp";
        var rented = ArrayPool<byte>.Shared.Rent(BufferBytes);
        try
        {
            if (!File.Exists(zstPath))
            {
                return new SnapshotCorrupt($"Compressed snapshot '{zstPath}' does not exist.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination) ?? ".");
            long rawBytes = 0;
            string rawSha;
            await using (var input = new FileStream(zstPath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferBytes, useAsync: true))
            await using (var decompressor = CreateBoundedDecompressionStream(input, BufferBytes, leaveOpen: true))
            await using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferBytes, useAsync: true))
            using (var rawHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                int read;
                while ((read = await decompressor.ReadAsync(rented.AsMemory(0, BufferBytes), cancellationToken)) > 0)
                {
                    if (read > maxRawBytes - rawBytes)
                    {
                        return new SnapshotCorrupt($"Decompressed snapshot exceeds the {maxRawBytes}-byte limit.");
                    }

                    if (rawBytes < MagicLength && !MagicPrefixMatches(rented.AsSpan(0, read), rawBytes))
                    {
                        return new SnapshotCorrupt("Decompressed snapshot is missing the SQLite header.");
                    }

                    rawHash.AppendData(rented, 0, read);
                    await output.WriteAsync(rented.AsMemory(0, read), cancellationToken);
                    rawBytes += read;
                }

                await output.FlushAsync(cancellationToken);
                output.Flush(flushToDisk: true);
                rawSha = Convert.ToHexStringLower(rawHash.GetCurrentHash());
            }

            if (rawBytes < MagicLength)
            {
                return new SnapshotCorrupt("Decompressed snapshot is shorter than the SQLite header.");
            }

            if (!string.IsNullOrEmpty(expectedRawSha256) && !string.Equals(rawSha, expectedRawSha256, StringComparison.OrdinalIgnoreCase))
            {
                return new SnapshotCorrupt($"Decompressed snapshot SHA-256 {rawSha} does not match expected {expectedRawSha256}.");
            }

            File.Move(tempPath, destination, overwrite: true);
            return new DecompressedSnapshotInfo(destination, rawBytes, rawSha);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ZstdException or InvalidDataException)
        {
            return new SnapshotCorrupt(ex.Message);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
            S3Streams.DeleteQuietly(tempPath);
        }
    }

    private static bool MagicPrefixMatches(ReadOnlySpan<byte> chunk, long offset)
    {
        var start = (int)offset;
        var length = Math.Min(MagicLength - start, chunk.Length);
        return chunk[..length].SequenceEqual(SqliteMagic.Slice(start, length));
    }
}
