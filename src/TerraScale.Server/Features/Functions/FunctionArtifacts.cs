using System.Collections.Concurrent;
using System.Security.Cryptography;
using TerraScale.Functions.Runtime;
using TerraScale.Server.Features.Files;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Features.Projects;

namespace TerraScale.Server.Features.Functions;

public sealed record UploadedPart(string Name, string Role, string MediaType, ReadOnlyMemory<byte> Bytes)
{
    public string Sha256 { get; } = Convert.ToHexStringLower(SHA256.HashData(Bytes.Span));
}

public readonly union ArtifactLoadOutcome(FunctionArtifact, StoreFailed);

public readonly union BlobLoadOutcome(byte[], StoreMissing, StoreFailed);

public sealed class FunctionArtifacts(
    FileCatalogStore catalog,
    FileObjectService files,
    PeerDiscovery discovery,
    ReplicatedBlobSync blobSync)
{
    public const string BucketName = "_functions";
    public const long MaxPartBytes = 64L * 1024 * 1024;
    public static readonly long CacheBytes = TerraScale.Functions.Hosting.ContainerResources.ArtifactCacheBytes(TerraScale.Functions.Hosting.ContainerResources.MemoryLimitBytes());

    private readonly ConcurrentDictionary<string, CachedArtifact> cache = new(StringComparer.Ordinal);
    private long cachedBytes;

    public static FunctionArtifactRole? EngineRole(string role) => role switch
    {
        "module" => FunctionArtifactRole.Module,
        "dependency" => FunctionArtifactRole.Dependency,
        "linemap" => FunctionArtifactRole.LineMap,
        _ => null,
    };

    public static FunctionArtifact ToArtifact(FunctionLanguage language, IEnumerable<UploadedPart> parts, IReadOnlyList<string> exports) =>
        FunctionArtifact.Create(
            language,
            [.. parts.Where(static part => EngineRole(part.Role) is not null).Select(static part => new FunctionArtifactPart(part.Name, EngineRole(part.Role)!.Value, part.Bytes, part.Sha256))],
            exports);

    public const string ManifestPath = "manifest.json";
    public const string SourcesPath = "sources.tar.zst";

    public static string BuildPath(string name) => "build/" + name;

    public static string VersionPrefix(string function, string versionId) => $"{function}/{versionId}/";

    private static string Key(string function, string versionId, string path) => VersionPrefix(function, versionId) + path;

    public async ValueTask<StoreWriteOutcome> SaveAsync(string projectId, string function, string versionId, string path, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        if (!await ReadyAsync(cancellationToken))
        {
            return new StoreFailed("file storage on this server is still syncing");
        }

        var bucket = await BucketAsync(projectId, create: true, cancellationToken);
        if (bucket is not FileBucketRecord found)
        {
            return bucket switch
            {
                StoreFailed failed => failed,
                StoreMissing => new StoreFailed("the function storage could not be created"),
                FileBucketRecord => new StoreFailed("the function storage could not be created"),
            };
        }

        using var body = new MemoryStream(bytes.ToArray(), writable: false);
        return await files.UploadStreamAsync(
            projectId, found, Key(function, versionId, path), body, "application/octet-stream", bytes.Length, MaxPartBytes,
            new ObjectWriteConditions(default, default, null), 0L, cancellationToken) switch
        {
            FileObjectRecord => new StoreWritten(),
            FileBlobTooLarge => new StoreFailed("a part is larger than function storage accepts"),
            FileCatalogConflict conflict => new StoreFailed(conflict.Message),
            FileBlobPreconditionFailed => new StoreFailed("the part was written twice at once"),
            FileBlobInvalidKey invalid => new StoreFailed(invalid.Message),
            FileBlobNotFound => new StoreFailed("the function storage disappeared during the upload"),
            FileBlobIoFailure io => new StoreFailed(io.Message),
        };
    }

    public async ValueTask<BlobLoadOutcome> LoadBlobAsync(string projectId, string function, string versionId, string path, string sha256, long sizeBytes, CancellationToken cancellationToken)
    {
        if (sizeBytes is < 0 or > MaxPartBytes)
        {
            return new StoreFailed("the stored part has an impossible size");
        }

        var record = await catalog.GetObjectByNameAsync(projectId, BucketName, Key(function, versionId, path), cancellationToken);
        return record switch
        {
            FileObjectRecord found when found.SizeBytes == sizeBytes => await OpenAsync(found, sha256, fetch: true, cancellationToken),
            FileObjectRecord => new StoreFailed("a stored part has a different size than recorded"),
            FileCatalogNotFound => new StoreMissing(),
            FileCatalogStorageError error => new StoreFailed(error.Message),
        };
    }

    private async ValueTask<BlobLoadOutcome> OpenAsync(FileObjectRecord record, string sha256, bool fetch, CancellationToken cancellationToken) =>
        await files.OpenReadStreamAsync(record, null, cancellationToken) switch
        {
            FileDownloadStream stream => await ReadAsync(stream, record.SizeBytes, sha256, cancellationToken),
            FileBlobNotFound when fetch => await blobSync.FetchForReadAsync(record, cancellationToken) switch
            {
                BlobFetched => await OpenAsync(record, sha256, fetch: false, cancellationToken),
                BlobFetchPending => new StoreFailed("the part is still being copied to this server"),
                BlobFetchFailed failed => new StoreFailed(failed.Reason),
            },
            FileBlobNotFound => new StoreMissing(),
            FileBlobRangeNotSatisfiable => new StoreFailed("the stored part could not be read"),
            FileBlobInvalidKey invalid => new StoreFailed(invalid.Message),
            FileBlobIoFailure io => new StoreFailed(io.Message),
        };

    private static async ValueTask<BlobLoadOutcome> ReadAsync(FileDownloadStream download, long size, string sha256, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = download;
            if (stream.ContentLength != size || stream.IsPartial)
            {
                return new StoreFailed("the stored part has a different size than recorded");
            }

            var bytes = new byte[size];
            var content = stream.Content;
            if (await content.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken) != bytes.Length
                || await content.ReadAsync(new byte[1], cancellationToken) != 0)
            {
                return new StoreFailed("the stored part has a different size than recorded");
            }

            return string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)), sha256, StringComparison.Ordinal)
                ? bytes
                : new StoreFailed("a stored part does not match its SHA-256");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or HttpRequestException)
        {
            return new StoreFailed("the stored part could not be read");
        }
    }

    public async ValueTask<ArtifactLoadOutcome> LoadAsync(VersionRecord version, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(version);
        var key = version.ProjectId + ":" + version.ArtifactSha256;
        if (cache.TryGetValue(key, out var cached))
        {
            cached.Touch();
            return cached.Artifact;
        }

        var language = FunctionNames.Language(version.Language) ?? FunctionLanguage.JavaScript;
        var parts = new List<FunctionArtifactPart>();
        foreach (var part in version.Parts)
        {
            if (EngineRole(part.Role) is not { } role)
            {
                continue;
            }

            switch (await LoadBlobAsync(version.ProjectId, version.Function, version.Id, BuildPath(part.Name), part.Sha256, part.SizeBytes, cancellationToken))
            {
                case byte[] bytes:
                    parts.Add(new FunctionArtifactPart(part.Name, role, bytes, part.Sha256));
                    break;
                case StoreMissing:
                    return new StoreFailed($"the part {part.Name} has not reached this server yet");
                case StoreFailed failed:
                    return failed;
            }
        }

        var artifact = FunctionArtifact.Create(language, parts, [.. version.Handlers.Select(static handler => handler.Name)]);
        if (!string.Equals(artifact.Sha256, version.ArtifactSha256, StringComparison.Ordinal))
        {
            return new StoreFailed("the stored artifact does not match its SHA-256");
        }

        Remember(key, artifact);
        return artifact;
    }

    public ValueTask<StoreWriteOutcome> DeleteVersionAsync(string projectId, string function, string versionId, CancellationToken cancellationToken) =>
        DeletePrefixAsync(projectId, VersionPrefix(function, versionId), cancellationToken);

    public ValueTask<StoreWriteOutcome> PurgeAsync(string projectId, string function, CancellationToken cancellationToken) =>
        DeletePrefixAsync(projectId, function + "/", cancellationToken);

    private async ValueTask<StoreWriteOutcome> DeletePrefixAsync(string projectId, string prefix, CancellationToken cancellationToken)
    {
        if (await BucketAsync(projectId, create: false, cancellationToken) is not FileBucketRecord bucket)
        {
            return new StoreWritten();
        }

        var deleted = false;
        while (true)
        {
            var page = await catalog.ListObjectsAsync(bucket.Id, prefix, null, CursorPagination.MaxLimit, null, cancellationToken);
            if (page is FileCatalogStorageError listError)
            {
                return new StoreFailed(listError.Message);
            }

            var items = page is FileObjectListPage found ? found.Items : [];
            if (items.Count == 0)
            {
                break;
            }

            foreach (var item in items)
            {
                switch (await catalog.DeleteObjectAsync(bucket.Id, item.Key, new ObjectWriteConditions(default, default, null), cancellationToken))
                {
                    case DeletedObjectResult:
                        deleted = true;
                        break;
                    case FileCatalogNotFound:
                    case FileCatalogPreconditionFailed:
                        break;
                    case FileCatalogStorageError error:
                        return new StoreFailed(error.Message);
                }
            }
        }

        if (deleted)
        {
            files.SignalJobs();
        }

        return new StoreWritten();
    }

    private async ValueTask<ReadyBucket> BucketAsync(string projectId, bool create, CancellationToken cancellationToken) =>
        await catalog.GetBucketByNameAsync(projectId, BucketName, cancellationToken) switch
        {
            FileBucketRecord bucket => bucket,
            FileCatalogNotFound when create => await catalog.CreateInternalBucketAsync(projectId, BucketName, cancellationToken) switch
            {
                FileBucketRecord bucket => bucket,
                FileCatalogConflict => await catalog.GetBucketByNameAsync(projectId, BucketName, cancellationToken) switch
                {
                    FileBucketRecord bucket => bucket,
                    FileCatalogNotFound => new StoreMissing(),
                    FileCatalogStorageError error => new StoreFailed(error.Message),
                },
                FileCatalogValidation invalid => new StoreFailed(invalid.Message),
                FileCatalogStorageError error => new StoreFailed(error.Message),
            },
            FileCatalogNotFound => new StoreMissing(),
            FileCatalogStorageError error => new StoreFailed(error.Message),
        };

    private readonly union ReadyBucket(FileBucketRecord, StoreMissing, StoreFailed);

    private async ValueTask<bool> ReadyAsync(CancellationToken cancellationToken)
    {
        if (catalog.FileRoutesOpenLatched)
        {
            return true;
        }

        var peers = discovery.GetPeers();
        var contacts = new FilePeerContact[peers.Count];
        for (var i = 0; i < peers.Count; i++)
        {
            contacts[i] = new FilePeerContact(peers[i].Node, discovery.FirstContactAt(peers[i].Node));
        }

        return await catalog.ReadinessAsync(contacts, cancellationToken) switch
        {
            FileRoutesOpen => true,
            FileRoutesImporting => false,
            FileRoutesSyncing => false,
        };
    }

    private void Remember(string key, FunctionArtifact artifact)
    {
        var size = artifact.Parts.Sum(static part => (long)part.Bytes.Length);
        if (size > CacheBytes / 4 || !cache.TryAdd(key, new CachedArtifact(artifact, size)))
        {
            return;
        }

        if (Interlocked.Add(ref cachedBytes, size) <= CacheBytes)
        {
            return;
        }

        foreach (var oldest in cache.OrderBy(static entry => entry.Value.LastUsed).ToList())
        {
            if (Interlocked.Read(ref cachedBytes) <= CacheBytes * 3 / 4)
            {
                break;
            }

            if (cache.TryRemove(oldest.Key, out var removed))
            {
                _ = Interlocked.Add(ref cachedBytes, -removed.Size);
            }
        }
    }

    private sealed class CachedArtifact(FunctionArtifact artifact, long size)
    {
        private long lastUsed = Environment.TickCount64;

        public FunctionArtifact Artifact { get; } = artifact;

        public long Size { get; } = size;

        public long LastUsed => Interlocked.Read(ref lastUsed);

        public void Touch() => Interlocked.Exchange(ref lastUsed, Environment.TickCount64);
    }
}
