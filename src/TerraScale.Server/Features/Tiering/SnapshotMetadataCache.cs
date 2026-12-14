using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine.Storage;
using TerraScale.Server.Infrastructure;
using TerraScale.Storage;
using ZstdSharp;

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

    private const int NavigationBytes = 512 * 1024;
    private const int NavigationBudget = 64 * 1024 * 1024;
    private const int NavigationFiles = 512;
    private readonly Lock _publish = new();

    internal async ValueTask SaveNavigationAsync(DatabaseStorageState state, string path, CancellationToken token)
    {
        var pages = SnapshotNavigation.Capture(path, state.RawBytes, token);
        if (pages is null)
        {
            return;
        }

        try
        {
            using var compressor = new Compressor(3);
            var stamp = Stamp(state);
            for (var count = pages.Length / SnapshotNavigation.EntryBytes; count > 0; count /= 2)
            {
                var compressed = compressor.Wrap(pages.AsSpan(0, count * SnapshotNavigation.EntryBytes));
                if (compressed.Length > NavigationBytes - SHA256.HashSizeInBytes)
                {
                    continue;
                }

                var bytes = new byte[SHA256.HashSizeInBytes + compressed.Length];
                HMACSHA256.HashData(stamp, compressed, bytes);
                compressed.CopyTo(bytes.AsSpan(SHA256.HashSizeInBytes));
                await WriteAsync(NavigationPath(state.ProjectId, state.DatabaseKey), bytes, navigation: true);
                return;
            }
        }
        catch (ZstdException)
        {
            return;
        }
    }

    internal async ValueTask<SnapshotNavigation?> ReadNavigationAsync(DatabaseStorageState state, CancellationToken token)
    {
        var bytes = await ReadAsync(NavigationPath(state.ProjectId, state.DatabaseKey), NavigationBytes, token);
        if (bytes is not { Length: > SHA256.HashSizeInBytes })
        {
            return null;
        }

        var compressed = bytes.AsSpan(SHA256.HashSizeInBytes);
        if (!HMACSHA256.HashData(Stamp(state), compressed).AsSpan().SequenceEqual(bytes.AsSpan(0, SHA256.HashSizeInBytes)))
        {
            return null;
        }

        try
        {
            var length = Decompressor.GetDecompressedSize(compressed);
            if (length is 0 or > SnapshotNavigation.MaxBytes)
            {
                return null;
            }

            var pages = GC.AllocateUninitializedArray<byte>((int)length);
            return SnapshotStreamCodec.TryDecodeBlock(compressed, pages) ? SnapshotNavigation.Decode(pages, state.RawBytes) : null;
        }
        catch (ZstdException)
        {
            return null;
        }
    }

    private static string Digest(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    private string NavigationPath(string projectId, string databaseKey) =>
        Path.Combine(_folder, $"p-{Digest(projectId)}-{Digest(databaseKey)}");

    internal void RemoveDatabase(string databaseKey)
    {
        if (TieredStorageService.TryParseDatabaseKey(databaseKey, out var projectId, out _))
        {
            Delete(NavigationPath(projectId, databaseKey));
        }
    }

    internal void RemoveProject(string projectId)
    {
        try
        {
            foreach (var path in Directory.EnumerateFiles(_folder, $"p-{Digest(projectId)}-*"))
            {
                Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }
    }

    private void PublishNavigation(string temporary, string path, int length)
    {
        lock (_publish)
        {
            var files = new DirectoryInfo(_folder).GetFiles("p-*");
            var remaining = NavigationBudget - length;
            var slots = NavigationFiles - 1;
            foreach (var file in files.OrderByDescending(static file => file.LastWriteTimeUtc))
            {
                if (file.FullName == path)
                {
                    continue;
                }

                if (slots == 0 || file.Length > remaining)
                {
                    file.Delete();
                    continue;
                }

                remaining -= (int)file.Length;
                slots--;
            }

            File.Move(temporary, path, true);
        }
    }

    private static void Delete(string path)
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

    private async ValueTask WriteAsync(string path, ReadOnlyMemory<byte> bytes, bool navigation = false)
    {
        try
        {
            Directory.CreateDirectory(_folder);
            var temporary = Path.Combine(_folder, Path.GetRandomFileName());
            try
            {
                await File.WriteAllBytesAsync(temporary, bytes);
                if (navigation)
                {
                    PublishNavigation(temporary, path, bytes.Length);
                }
                else
                {
                    File.Move(temporary, path, true);
                }
            }
            finally
            {
                Delete(temporary);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }
    }
}
