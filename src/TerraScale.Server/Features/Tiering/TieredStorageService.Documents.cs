using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;
using TerraScale.Storage;
using ZstdSharp;

namespace TerraScale.Server.Features.Tiering;

public sealed partial class TieredStorageService
{
    private enum BlockKind { Data, Directory, WholeSnapshot }

    private const string DocumentSuffix = ".points";
    private readonly SnapshotBlockCache _blocks = new();
    private readonly BoundedLruCache<bool> _independentDeletes = new(1024);
    private readonly SemaphoreSlim _coldReads = new(8);
    private sealed record ReadIndex(DatabaseStorageState State, SnapshotRanges? Ranges, ColdDocumentIndex? Documents);
    private readonly SnapshotMetadataCache _metadata;
    private readonly BoundedLruCache<ReadIndex> _indexedSnapshots = new(1024);
    private readonly KeyedGatePool _fetchGates = new();

    private static bool MatchesDigest(ReadOnlySpan<byte> data, string expected)
    {
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        Span<char> hex = stackalloc char[SHA256.HashSizeInBytes * 2];
        SHA256.HashData(data, digest);
        return Convert.TryToHexStringLower(digest, hex, out _) && hex.SequenceEqual(expected);
    }

    private static string BlockCacheKey(string key, SnapshotBlock block) => $"{key}:{block.Offset}:{block.Sha256}";

    internal async ValueTask<bool> HasIndependentDeletesAsync(string databaseKey, CancellationToken token) =>
        await _store.GetAsync(databaseKey, token) is DatabaseStorageState { Tier: StorageTier.Cold, S3Key: { } key }
        && (_independentDeletes.TryGet(key, out var independent) ? independent
            : _indexedSnapshots.TryGet(key, out var manifest) && manifest.Documents is { IndependentDeletes: true });

    internal async ValueTask<ColdReadOutcome?> ReadColdAsync(
        ReplicationCoordinator coordinator, string databaseKey, ColdReadRequest request, CancellationToken token)
    {
        if (!IsEnabled || !_config.DocumentIndexEnabled || !Identifiers.IsValidName(request.Collection)
            || coordinator.CheckReadGate(databaseKey) is not GateOpen || coordinator.PendingTieFor(databaseKey) is not null
            || await _store.GetAsync(databaseKey, token) is not DatabaseStorageState
                { Tier: StorageTier.Cold, Legacy: false, S3Key: { } key } state
            || state.NodeId != NodeId || !key.StartsWith($"{NodePrefix(NodeId, databaseKey)}snapshots/", StringComparison.Ordinal))
        {
            return null;
        }

        if ((request.SmallSnapshotOnly && state.RawBytes > 2 * 1024 * 1024)
            || state.DatabaseKey != databaseKey || state.RawBytes <= 0 || state.RawBytes > _config.MaxSnapshotBytes
            || state.CompressedBytes <= 0 || state.CompressedBytes > _config.MaxSnapshotBytes
            || state.RawSha256 is not { Length: 64 } || state.LastEvictedNode != NodeId)
        {
            return null;
        }

        ColdReadOutcome? result;
        await _coldReads.WaitAsync(token);
        try
        {
            var catalogKey = $"{key}:{state.RawSha256}";
            var single = FitsSingleBlock(state);
            var index = single ? null : await GetIndexAsync(state, key, token);
            if (single)
            {
                var block = new SnapshotBlock(0, (int)state.CompressedBytes, (int)state.RawBytes, state.RawSha256);
                if (await ReadBlockAsync(key, block, state.CompressedBytes, token, BlockKind.WholeSnapshot) is not { } data)
                {
                    return null;
                }

                result = await _engine.ReadSnapshotAsync(request, state.RawBytes, state.RestoreEpoch,
                    (offset, raw, compressed, ct) => ValueTask.FromResult<SnapshotSegment?>(
                        offset == 0 ? new SnapshotSegment(0, data, block.Length) : null),
                    independent => _independentDeletes.Set(key, independent), token, snapshotKey: catalogKey);
            }
            else if (index?.Ranges is { } ranges && ranges.HasValidRoot(state.CompressedBytes))
            {
                using var buffers = request.Operation is ColdDocumentLookup ? new SnapshotReadBuffers() : null;
                result = await _engine.ReadSnapshotAsync(request, state.RawBytes, state.RestoreEpoch,
                    (offset, raw, compressed, ct) => ReadFrameAsync(state, ranges, offset, raw, compressed, buffers, ct),
                    independent => _independentDeletes.Set(key, independent), token,
                    await GetNavigationAsync(state, catalogKey, token), catalogKey);
            }
            else if (request.Operation is ColdDocumentLookup { Include: not { Count: > 0 } } lookup
                && index?.Documents is { Levels: >= 1 and <= 6, Root: { } root } legacyIndex
                && root.Offset >= 0 && root.Offset <= _config.MaxSnapshotBytes - root.Length)
            {
                var legacy = await LookupAsync(key + DocumentSuffix, legacyIndex, request.Collection, lookup.Id, token);
                result = legacy is { } doc ? (ColdReadOutcome)doc : null;
            }
            else
            {
                return null;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or ZstdException or InvalidDataException)
        {
            LogDocumentIndexError(_logger, ex);
            return null;
        }
        finally
        {
            _coldReads.Release();
        }

        if (result is null)
        {
            return null;
        }

        using var lease = await _engine.Gates.AcquireAsync(databaseKey, token);
        if (_engine.DatabaseExists(databaseKey) || coordinator.CheckReadGate(databaseKey) is not GateOpen
            || coordinator.PendingTieFor(databaseKey) is not null)
        {
            return null;
        }

        if (await _store.GetAsync(databaseKey, token) is not DatabaseStorageState latest || latest != state
            || await _backups.GetAuthoritativeEpochAsync(databaseKey, token) is not long epoch || epoch != state.RestoreEpoch)
        {
            return null;
        }

        var tombstone = await _engine.GetDatabaseTombstoneAsync(databaseKey, token);
        return tombstone switch
        {
            DatabaseTombstone deleted when deleted.Hlc >= state.MaxHlc => null,
            DatabaseTombstone => result,
            DatabaseTombstoneMissing => result,
            StorageFailure => null,
        };
    }

    private static bool FitsSingleBlock(DatabaseStorageState state) =>
        state.RawBytes is > 0 and <= SnapshotRanges.FrameSize && state.CompressedBytes > 0
            && state.CompressedBytes <= Compressor.GetCompressBound((int)state.RawBytes);

    private async ValueTask<SnapshotNavigation?> GetNavigationAsync(DatabaseStorageState state, string key, CancellationToken token)
    {
        if (_engine.TryGetSnapshotNavigation(key, out var pages))
        {
            return pages;
        }

        using var lease = await _fetchGates.AcquireAsync(key, token);
        if (_engine.TryGetSnapshotNavigation(key, out pages))
        {
            return pages;
        }

        var local = await _metadata.ReadNavigationAsync(state, token);
        _engine.RememberSnapshotNavigation(key, local);
        return local;
    }

    private async ValueTask<ReadIndex?> GetIndexAsync(DatabaseStorageState state, string key, CancellationToken token)
    {
        if (_indexedSnapshots.TryGet(key, out var cached) && cached.State == state)
        {
            return cached;
        }

        using var fetch = await _fetchGates.AcquireAsync(key, token);
        if (_indexedSnapshots.TryGet(key, out cached) && cached.State == state)
        {
            return cached;
        }

        if (await _metadata.ReadIndexAsync(state, token) is { } local)
        {
            var index = new ReadIndex(state, local, null);
            _indexedSnapshots.Set(key, index);
            return index;
        }

        return await ReadManifestAsync(ManifestKey(state.DatabaseKey), state.DatabaseKey, token) is TieredManifest manifest
            ? await RememberIndexAsync(state, manifest, null) : null;
    }

    private async ValueTask<ReadIndex?> RememberIndexAsync(
        DatabaseStorageState state, TieredManifest manifest, IReadOnlyList<SnapshotDirectory>? directories)
    {
        if (FitsSingleBlock(state) || state.S3Key is not { } key || manifest.SnapshotKey != key || manifest.DatabaseKey != state.DatabaseKey
            || manifest.EvictedByNode != NodeId || manifest.RawSha256 != state.RawSha256
            || manifest.LastSeq != state.LastSeq || manifest.Hlc != state.MaxHlc || manifest.RestoreEpoch != state.RestoreEpoch
            || manifest.RawBytes != state.RawBytes || manifest.CompressedBytes != state.CompressedBytes
            || (manifest.Ranges is null && manifest.Documents is null))
        {
            return null;
        }

        var index = new ReadIndex(state, manifest.Ranges, manifest.Documents);
        _indexedSnapshots.Set(key, index);
        if (manifest.Ranges is { } ranges && ranges.HasValidRoot(state.CompressedBytes))
        {
            await _metadata.SaveIndexAsync(state, ranges);
            if (directories is not null)
            {
                foreach (var directory in directories)
                {
                    await _metadata.SaveDirectoryAsync(directory.Sha256, directory.Compressed);
                }
            }
        }

        return index;
    }

    private async ValueTask<SnapshotSegment?> ReadFrameAsync(
        DatabaseStorageState state, SnapshotRanges ranges, long offset, int remainingRaw, int remainingCompressed,
        SnapshotReadBuffers? buffers, CancellationToken token)
    {
        long start = 0;
        var end = state.RawBytes;
        if (state.S3Key is not { } key || offset < 0 || offset >= end)
        {
            return null;
        }

        if (ranges.FrameBytes == SnapshotRanges.FrameSize)
        {
            var number = offset / SnapshotRanges.FrameSize;
            if ((number >> (ranges.Levels * SnapshotRanges.LevelBits)) != 0)
            {
                return null;
            }

            start = number * SnapshotRanges.FrameSize;
            end = Math.Min(end, start + SnapshotRanges.FrameSize);
        }

        var block = ranges.Root;
        for (var level = ranges.Levels - 1; level >= 0; level--)
        {
            if (block.RawLength is <= 0 or > SnapshotRanges.FrameSize)
            {
                return null;
            }

            ReadOnlyMemory<byte>? page = level == ranges.Levels - 1 && ranges.InlineDirectory is { } inline
                ? inline : await ReadBlockAsync(key, block, state.CompressedBytes, token, BlockKind.Directory);
            if (page is null || ranges.Child(page.Value.Span, level, offset, ref start, ref end) is not { } child || child.Length <= 0
                || child.Offset > block.Offset - child.Length)
            {
                return null;
            }

            block = child;
        }

        return block.RawLength == end - start && block.RawLength <= SnapshotRanges.FrameSize && block.RawLength <= remainingRaw
            && block.Length <= remainingCompressed
            && await ReadBlockAsync(key, block, state.CompressedBytes, token, buffers: buffers) is { } data
            && data.Length == block.RawLength ? new SnapshotSegment(start, data, block.Length) : null;
    }

    private async ValueTask<GetDocumentOutcome?> LookupAsync(
        string key, ColdDocumentIndex index, string collection, string id, CancellationToken token)
    {
        var block = index.Root;
        var total = block.Offset + block.Length;
        for (var level = 0; level < index.Levels; level++)
        {
            if (await ReadBlockAsync(key, block, total, token) is not { } page
                || JsonSerializer.Deserialize<ColdEntry[]>(page.Span, ServerJson.Options) is not { Length: > 0 and <= 128 } entries)
            {
                return null;
            }

            ColdEntry? found = null;
            foreach (var entry in entries)
            {
                if (entry is not { Collection: not null, FirstId: not null, Block: not null })
                {
                    return null;
                }

                var order = string.CompareOrdinal(entry.Collection, collection);
                if (order > 0 || (order == 0 && string.CompareOrdinal(entry.FirstId, id) > 0))
                {
                    break;
                }

                found = entry;
            }

            if (found is null || (level + 1 == index.Levels && found.Collection != collection))
            {
                return null;
            }

            if (found.Block.Offset >= block.Offset)
            {
                return null;
            }

            block = found.Block;
        }

        return await ReadBlockAsync(key, block, total, token) is { } data
            ? FindDocument(data.Span, collection, id)
            : null;
    }

    private static GetDocumentOutcome? FindDocument(ReadOnlySpan<byte> data, string collection, string id)
    {
        Span<byte> target = stackalloc byte[128];
        var length = Encoding.ASCII.GetBytes(id, target);
        while (!data.IsEmpty)
        {
            if (data.Length < 5)
            {
                return null;
            }

            var idLength = data[0];
            var bytes = BinaryPrimitives.ReadInt32LittleEndian(data[1..]);
            if (bytes <= 0 || bytes > data.Length - 5 - idLength)
            {
                return null;
            }

            if (data.Slice(5, idLength).SequenceEqual(target[..length]))
            {
                var document = JsonSerializer.Deserialize<StoredDocument>(data.Slice(5 + idLength, bytes), ServerJson.Options);
                return document is { Data: not null } && document.Id == id ? (GetDocumentOutcome)document : null;
            }

            data = data[(5 + idLength + bytes)..];
        }

        return new DocumentNotFound(collection, id);
    }

    private async ValueTask<ReadOnlyMemory<byte>?> ReadBlockAsync(
        string key, SnapshotBlock block, long total, CancellationToken token, BlockKind kind = BlockKind.Data,
        SnapshotReadBuffers? buffers = null)
    {
        if (block.RawLength is < 0 or > 8 * 1024 * 1024 || block.Length < 1
            || block.Length > Compressor.GetCompressBound(block.RawLength) || block.Offset < 0
            || block.Offset > total - block.Length || block.Sha256 is not { Length: 64 })
        {
            return null;
        }

        var cacheKey = BlockCacheKey(key, block);
        if (_blocks.TryGet(cacheKey, block.RawLength, decode: false, out var cached))
        {
            return cached;
        }

        using var fetch = await _fetchGates.AcquireAsync(cacheKey, token);
        if (_blocks.TryGet(cacheKey, block.RawLength, decode: true, out cached))
        {
            return cached;
        }

        if (kind == BlockKind.Directory && await _metadata.ReadDirectoryAsync(block, token) is { } local
            && local.Length == block.Length && MatchesDigest(local, block.Sha256))
        {
            var decoded = GC.AllocateUninitializedArray<byte>(block.RawLength);
            if (SnapshotStreamCodec.TryDecodeBlock(local, decoded))
            {
                _blocks.SetVerified(cacheKey, decoded, local);
                return decoded;
            }
        }

        var end = block.Offset + block.Length - 1;
        var options = new ObjectGetOptions(new ByteRange(block.Offset, end), MaxBytes: block.Length, SkipSidecar: true);
        if (await _s3.OpenReadAsync(key, options, token) is not ObjectStreamReader reader)
        {
            return null;
        }

        await using var stream = reader;
        if (reader.Head.ContentRange != new ContentRangeInfo(block.Offset, end, total) || reader.Head.SizeBytes != block.Length)
        {
            return null;
        }

        var compressed = ArrayPool<byte>.Shared.Rent(block.Length);
        try
        {
            await reader.Content.ReadExactlyAsync(compressed.AsMemory(0, block.Length), token);
            var data = compressed.AsSpan(0, block.Length);
            if (kind == BlockKind.WholeSnapshot)
            {
                var bytes = GC.AllocateUninitializedArray<byte>(block.RawLength);
                if (!SnapshotStreamCodec.TryDecodeBlock(data, bytes) || !MatchesDigest(bytes, block.Sha256))
                {
                    return null;
                }

                _blocks.SetVerified(cacheKey, bytes, data);
                return bytes;
            }

            if (!MatchesDigest(data, block.Sha256)
                || _blocks.DecodeAndStore(cacheKey, data, block.RawLength, buffers) is not { } decoded)
            {
                return null;
            }

            if (kind == BlockKind.Directory)
            {
                await _metadata.SaveDirectoryAsync(block.Sha256, compressed.AsMemory(0, block.Length));
            }

            return decoded;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(compressed);
        }
    }

    [LoggerMessage(EventId = 7445, Level = LogLevel.Warning, Message = "Cold document index unavailable, using the database snapshot")]
    private static partial void LogDocumentIndexError(ILogger logger, Exception exception);
}
