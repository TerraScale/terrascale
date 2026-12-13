using System.Buffers.Binary;
using System.IO.Pipelines;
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
using ZstdSharp.Unsafe;

namespace TerraScale.Server.Features.Tiering;

public sealed partial class TieredStorageService
{
    private const string DocumentSuffix = ".points";
    private readonly BoundedLruCache<byte[]> _blocks = new(256);
    private readonly BoundedLruCache<bool> _failedIndexes = new(1024);
    private readonly BoundedLruCache<TieredManifest> _indexedSnapshots = new(1024);
    private readonly KeyedGatePool _fetchGates = new();

    private static string BlockCacheKey(string key, ColdBlock block) => $"{key}:{block.Offset}:{block.Sha256}";

    internal async ValueTask<bool> HasIndependentDeletesAsync(string databaseKey, CancellationToken token) =>
        await _store.GetAsync(databaseKey, token) is DatabaseStorageState { Tier: StorageTier.Cold, S3Key: { } key }
        && _indexedSnapshots.TryGet(key, out var manifest) && manifest.Documents is { IndependentDeletes: true };

    private async ValueTask<ColdDocumentIndex?> UploadDocumentsAsync(string path, string snapshotKey, CancellationToken token)
    {
        if (!_config.DocumentIndexEnabled)
        {
            return null;
        }

        var key = snapshotKey + DocumentSuffix;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 1024 * 1024, resumeWriterThreshold: 512 * 1024, useSynchronizationContext: false));
        using var writer = new ColdDocumentWriter(pipe.Writer, (block, page) => _blocks.Set(BlockCacheKey(key, block), page), stop.Token);
        var producer = Task.Run(() => writer.BuildAsync(path), CancellationToken.None);
        var published = false;
        try
        {
            ObjectPutOutcome put;
            ColdDocumentIndex? index;
            try
            {
                await using var source = pipe.Reader.AsStream(leaveOpen: true);
                put = await _s3.PutStreamAsync(key, source, new ObjectPutOptions(MaxBytes: _config.MaxSnapshotBytes, SkipSidecar: true), token);
            }
            finally
            {
                await pipe.Reader.CompleteAsync();
                if (!producer.IsCompleted)
                {
                    await stop.CancelAsync();
                }

                index = await producer;
            }

            if (index is not null && put is ObjectPutResult saved && saved.SizeBytes == index.Root.Offset + index.Root.Length)
            {
                published = true;
                return index;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            await RemoveSnapshotOrEnqueueAsync(snapshotKey, CancellationToken.None);
            throw;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ZstdException or JsonException)
        {
            LogDocumentIndexError(_logger, ex);
        }
        finally
        {
            if (!published)
            {
                await RemoveSnapshotOrEnqueueAsync(key, CancellationToken.None);
            }
        }

        LogDocumentIndexSkipped(_logger);
        return null;
    }

    internal async ValueTask<GetDocumentOutcome?> ReadColdDocumentAsync(
        ReplicationCoordinator coordinator, string databaseKey, string collection, string id, CancellationToken token)
    {
        if (!IsEnabled || !_config.DocumentIndexEnabled || !Identifiers.IsValidName(collection)
            || await _store.GetAsync(databaseKey, token) is not DatabaseStorageState
                { Tier: StorageTier.Cold, Legacy: false, S3Key: { } key } state
            || state.NodeId != NodeId || !key.StartsWith($"{NodePrefix(NodeId, databaseKey)}snapshots/", StringComparison.Ordinal))
        {
            return null;
        }

        if (!_indexedSnapshots.TryGet(key, out var manifest))
        {
            using var fetch = await _fetchGates.AcquireAsync(key, token);
            if (!_indexedSnapshots.TryGet(key, out manifest))
            {
                if (await ReadManifestAsync(ManifestKey(databaseKey), databaseKey, token) is not TieredManifest current
                    || current.SnapshotKey != key || current.Documents is null)
                {
                    return null;
                }

                manifest = current;
                _indexedSnapshots.Set(key, manifest);
            }
        }

        if (manifest.Documents is not { Levels: >= 1 and <= 6, Root: { } root } index
            || manifest.EvictedByNode != NodeId || manifest.RawSha256 != state.RawSha256
            || manifest.LastSeq != state.LastSeq || manifest.Hlc != state.MaxHlc || manifest.RestoreEpoch != state.RestoreEpoch
            || manifest.RawBytes != state.RawBytes || manifest.CompressedBytes != state.CompressedBytes
            || root.Offset < 0 || root.Offset > _config.MaxSnapshotBytes - root.Length)
        {
            return null;
        }

        GetDocumentOutcome? result;
        try
        {
            result = await LookupAsync(key + DocumentSuffix, index, collection, id, token);
        }
        catch (Exception ex) when (ex is IOException or JsonException or ZstdException or InvalidDataException)
        {
            LogDocumentIndexError(_logger, ex);
            result = null;
        }

        if (result is null)
        {
            _failedIndexes.Set(key, true);
            return null;
        }

        using var lease = await _engine.Gates.AcquireAsync(databaseKey, token);
        if (_engine.DatabaseExists(databaseKey) || coordinator.CheckReadGate(databaseKey) is not GateOpen
            || coordinator.PendingTieFor(databaseKey) is not null)
        {
            return null;
        }

        _store.Invalidate(_store.LocalDocumentId(databaseKey));
        if (await _store.GetAsync(databaseKey, token) is not DatabaseStorageState latest || latest != state
            || await _backups.GetAuthoritativeEpochAsync(databaseKey, token) is not long epoch || epoch != manifest.RestoreEpoch)
        {
            return null;
        }

        var tombstone = await _engine.GetDatabaseTombstoneAsync(databaseKey, token);
        return tombstone switch
        {
            DatabaseTombstone deleted when deleted.Hlc >= manifest.Hlc => null,
            DatabaseTombstone => result,
            DatabaseTombstoneMissing => result,
            StorageFailure => null,
        };
    }

    private async ValueTask<GetDocumentOutcome?> LookupAsync(
        string key, ColdDocumentIndex index, string collection, string id, CancellationToken token)
    {
        var block = index.Root;
        var total = block.Offset + block.Length;
        for (var level = 0; level < index.Levels; level++)
        {
            if (await ReadBlockAsync(key, block, total, token) is not { } page
                || JsonSerializer.Deserialize<ColdEntry[]>(page, ServerJson.Options) is not { Length: > 0 and <= ColdDocumentWriter.Fanout } entries)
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
                return new CollectionNotFound(collection);
            }

            if (found.Block.Offset >= block.Offset)
            {
                return null;
            }

            block = found.Block;
        }

        return await ReadBlockAsync(key, block, total, token) is { } data
            ? FindDocument(data, collection, id)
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

    private async ValueTask<byte[]?> ReadBlockAsync(string key, ColdBlock block, long total, CancellationToken token)
    {
        if (block.RawLength is < 0 or > ColdDocumentWriter.MaxBlockBytes || block.Length < 1
            || block.Length > Compressor.GetCompressBound(block.RawLength) || block.Offset < 0
            || block.Offset > total - block.Length || block.Sha256 is not { Length: 64 })
        {
            return null;
        }

        var cacheKey = BlockCacheKey(key, block);
        using var fetch = await _fetchGates.AcquireAsync(cacheKey, token);
        if (_blocks.TryGet(cacheKey, out var cached))
        {
            return cached;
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

        var compressed = new byte[block.Length];
        await reader.Content.ReadExactlyAsync(compressed, token);
        if (Convert.ToHexStringLower(SHA256.HashData(compressed)) != block.Sha256)
        {
            return null;
        }

        var bytes = new byte[block.RawLength];
        using var decoder = new Decompressor();
        decoder.SetParameter(ZSTD_dParameter.ZSTD_d_windowLogMax, 23);
        if (!decoder.TryUnwrap(compressed, bytes, out var written) || written != bytes.Length)
        {
            return null;
        }

        if (bytes.Length <= ColdDocumentWriter.TargetBytes)
        {
            _blocks.Set(cacheKey, bytes);
        }

        return bytes;
    }

    [LoggerMessage(EventId = 7445, Level = LogLevel.Warning, Message = "Cold document index unavailable, using the database snapshot")]
    private static partial void LogDocumentIndexError(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 7446, Level = LogLevel.Warning, Message = "Published a snapshot without a cold document index")]
    private static partial void LogDocumentIndexSkipped(ILogger logger);
}
