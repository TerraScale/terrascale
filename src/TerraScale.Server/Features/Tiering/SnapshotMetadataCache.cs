using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Server.Infrastructure;
using TerraScale.Storage;

namespace TerraScale.Server.Features.Tiering;

internal sealed class SnapshotMetadataCache(string dataDirectory)
{
    private const int IndexBytes = 4096;
    private const int DirectoryBytes = 32 * 1024;
    private readonly string _folder = Path.Combine(dataDirectory, "tiering", "read-cache");

    internal async ValueTask<SnapshotRanges?> ReadIndexAsync(DatabaseStorageState state, CancellationToken token)
    {
        var stamp = Stamp(state);
        var bytes = await ReadAsync(IndexPath(stamp), IndexBytes, token);
        if (bytes is not { Length: > SHA256.HashSizeInBytes })
        {
            return null;
        }

        var payload = bytes.AsSpan(SHA256.HashSizeInBytes);
        if (!HMACSHA256.HashData(stamp, payload).AsSpan().SequenceEqual(bytes.AsSpan(0, SHA256.HashSizeInBytes)))
        {
            return null;
        }

        try
        {
            var ranges = JsonSerializer.Deserialize<SnapshotRanges>(payload, ServerJson.Options);
            return ranges is not null && ranges.HasValidRoot(state.CompressedBytes) ? ranges : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal ValueTask SaveIndexAsync(DatabaseStorageState state, SnapshotRanges ranges)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(ranges, ServerJson.Options);
        if (payload.Length > IndexBytes - SHA256.HashSizeInBytes)
        {
            return ValueTask.CompletedTask;
        }

        var stamp = Stamp(state);
        var bytes = new byte[SHA256.HashSizeInBytes + payload.Length];
        HMACSHA256.HashData(stamp, payload, bytes);
        payload.CopyTo(bytes, SHA256.HashSizeInBytes);
        return WriteAsync(IndexPath(stamp), bytes);
    }

    internal ValueTask<byte[]?> ReadDirectoryAsync(SnapshotBlock block, CancellationToken token) =>
        block.Length <= DirectoryBytes
            ? ReadAsync(DirectoryPath(block.Sha256), block.Length, token)
            : ValueTask.FromResult<byte[]?>(null);

    internal ValueTask SaveDirectoryAsync(string sha256, ReadOnlyMemory<byte> compressed) =>
        compressed.Length <= DirectoryBytes ? WriteAsync(DirectoryPath(sha256), compressed) : ValueTask.CompletedTask;

    private static byte[] Stamp(DatabaseStorageState state)
    {
        var value = string.Create(CultureInfo.InvariantCulture,
            $"{state.NodeId}\n{state.DatabaseKey}\n{state.S3Key}\n{state.RawSha256}\n{state.RestoreEpoch}\n{state.MaxHlc}\n{state.LastSeq}\n{state.RawBytes}\n{state.CompressedBytes}");
        return SHA256.HashData(Encoding.UTF8.GetBytes(value));
    }

    private string IndexPath(byte[] stamp) =>
        Path.Combine(_folder, $"i-{BinaryPrimitives.ReadUInt16LittleEndian(stamp) % 4096:x3}");

    private string DirectoryPath(string digest)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(digest));
        return Path.Combine(_folder, $"d-{BinaryPrimitives.ReadUInt16LittleEndian(hash) % 1024:x3}");
    }

    private static async ValueTask<byte[]?> ReadAsync(string path, int limit, CancellationToken token)
    {
        try
        {
            using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, FileOptions.Asynchronous);
            var length = RandomAccess.GetLength(file);
            if (length < 1 || length > limit)
            {
                return null;
            }

            var bytes = GC.AllocateUninitializedArray<byte>((int)length);
            return await RandomAccess.ReadAsync(file, bytes, 0, token) == length ? bytes : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private async ValueTask WriteAsync(string path, ReadOnlyMemory<byte> bytes)
    {
        try
        {
            Directory.CreateDirectory(_folder);
            await File.WriteAllBytesAsync(path, bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }
    }
}
