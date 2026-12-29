using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Edge.Assets;

namespace TerraScale.Server.Features.Hosting.SharedAssets;

internal sealed class SharedAssetService(
    SharedAssetStore store,
    SharedAssetBlobs blobs,
    SharedAssetCache cache,
    SharedAssetBlobSweeper sweeper,
    AppReleaseStore apps,
    TimeProvider time)
{
    private const string InvalidNameMessage = "Use 1-32 lowercase letters, digits or hyphens. Start with a letter and end with a letter or digit.";

    public async ValueTask<SharedAssetBundleListResult> ListAsync(string projectId, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(projectId))
        {
            return SharedAssetErrors.Invalid("Invalid project ID.");
        }

        var loaded = await store.ListAsync(projectId, cancellationToken).ConfigureAwait(false);
        if (loaded is not SharedAssetBundleRecords records)
        {
            return loaded switch
            {
                HostingError error => error,
                SharedAssetBundleRecords => SharedAssetErrors.Storage(),
            };
        }

        var mounts = await ReadMountedByProjectAsync(projectId, cancellationToken).ConfigureAwait(false);
        var items = new SharedAssetBundleInfo[records.Items.Count];
        for (var i = 0; i < records.Items.Count; i++)
        {
            var record = records.Items[i];
            items[i] = SharedAssetDigest.ToInfo(record, mounts.TryGetValue(record.Key.Name, out var list) ? list : []);
        }

        return new SharedAssetBundleList(items);
    }

    public async ValueTask<SharedAssetBundleInfoResult> GetAsync(SharedAssetBundleKey key, CancellationToken cancellationToken)
    {
        if (!AppOrigins.IsValidName(key.Name))
        {
            return SharedAssetErrors.Invalid(InvalidNameMessage);
        }

        var loaded = await store.GetAsync(key, cancellationToken).ConfigureAwait(false);
        if (loaded is not SharedAssetBundleRecord record)
        {
            return loaded switch
            {
                HostingError error => error,
                SharedAssetBundleRecord => SharedAssetErrors.Storage(),
            };
        }

        var mountedBy = await FindMountingAppsAsync(key, cancellationToken).ConfigureAwait(false);
        return SharedAssetDigest.ToInfo(record, mountedBy ?? []);
    }

    public async ValueTask<AppBlobMissingResult> MissingBlobsAsync(
        SharedAssetBundleKey key,
        IReadOnlyList<string> digests,
        CancellationToken cancellationToken)
    {
        if (!AppOrigins.IsValidName(key.Name))
        {
            return SharedAssetErrors.Invalid(InvalidNameMessage);
        }

        return await blobs.MissingAsync(key, digests, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<AppBlobResult> PutBlobAsync(
        SharedAssetBundleKey key,
        string sha256,
        Stream content,
        long maxBytes,
        bool gzip,
        long maxEncodedBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (!AppOrigins.IsValidName(key.Name))
        {
            return SharedAssetErrors.Invalid(InvalidNameMessage);
        }

        if (!AppOrigins.IsValidVersion(sha256))
        {
            return SharedAssetErrors.Invalid("Blob digest must be a lowercase SHA-256 string.");
        }

        if (maxBytes is <= 0 or > SharedAssetLimits.MaxBundleBytes || maxEncodedBytes <= 0)
        {
            return SharedAssetErrors.Invalid("Invalid blob size limit.");
        }

        using var guard = sweeper.BeginDeploy(key);
        AppBlobResult stored;
        bool exceeded;
        bool invalidGzip;
        if (gzip)
        {
            await using var decoded = new BoundedGzipStream(content, maxBytes, maxEncodedBytes, leaveOpen: true);
            stored = await blobs.PutAsync(key, sha256, decoded, maxBytes, cancellationToken).ConfigureAwait(false);
            exceeded = decoded.AnyExceeded;
            invalidGzip = decoded.InvalidData;
        }
        else
        {
            await using var bounded = new BoundedReadStream(content, maxBytes, leaveOpen: true);
            stored = await blobs.PutAsync(key, sha256, bounded, maxBytes, cancellationToken).ConfigureAwait(false);
            exceeded = bounded.Exceeded;
            invalidGzip = false;
        }

        if (exceeded)
        {
            if (stored is AppBlob)
            {
                await blobs.DeleteAsync(key, sha256, CancellationToken.None).ConfigureAwait(false);
            }

            return new HostingError(StatusCodes.Status413PayloadTooLarge, "blob_too_large", $"The blob exceeds the maximum allowed size of {maxBytes} bytes.");
        }

        if (invalidGzip)
        {
            if (stored is AppBlob)
            {
                await blobs.DeleteAsync(key, sha256, CancellationToken.None).ConfigureAwait(false);
            }

            return SharedAssetErrors.Invalid("The gzip upload stream is malformed.");
        }

        return stored;
    }

    public async ValueTask<SharedAssetBundleInfoResult> CreateVersionAsync(
        SharedAssetBundleKey key,
        CreateSharedAssetVersionRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!AppOrigins.IsValidName(key.Name))
        {
            return SharedAssetErrors.Invalid(InvalidNameMessage);
        }

        if (request.ExpectedVersion is not null && !AppOrigins.IsValidVersion(request.ExpectedVersion))
        {
            return SharedAssetErrors.Invalid("Expected version must be a lowercase SHA-256 string.");
        }

        var (sorted, totalBytes, assetError) = AppReleaseDigest.ValidateAssets(request.Assets);
        if (assetError is not null)
        {
            return SharedAssetErrors.Invalid(assetError.Message);
        }

        if (sorted.Length == 0)
        {
            return SharedAssetErrors.Invalid("An asset bundle version must contain at least one file.");
        }

        using var guard = sweeper.BeginDeploy(key);
        var existingResult = await store.GetAsync(key, cancellationToken).ConfigureAwait(false);
        SharedAssetBundleRecord? existing = existingResult switch
        {
            SharedAssetBundleRecord found => found,
            HostingError { Status: 404 } => null,
            HostingError => null,
        };
        if (existingResult is HostingError loadError && loadError.Status != 404)
        {
            return loadError;
        }

        if (request.CreateOnly && existing is not null)
        {
            return SharedAssetErrors.Conflict();
        }

        if (request.ExpectedVersion is not null && existing?.Version != request.ExpectedVersion)
        {
            return SharedAssetErrors.Conflict();
        }

        var adapterKey = new AppKey(key.ProjectId, key.Name);
        for (var i = 0; i < sorted.Length; i++)
        {
            var entry = sorted[i];
            using var verified = await cache.Verifier.EnsureVerifiedAsync(adapterKey, entry, needPayload: false, cancellationToken).ConfigureAwait(false);
            switch (verified.Status)
            {
                case AppAssetVerifyStatus.AlreadyVerified:
                case AppAssetVerifyStatus.VerifiedBuffered:
                case AppAssetVerifyStatus.VerifiedSpool:
                case AppAssetVerifyStatus.VerifiedStreamOnly:
                    break;
                case AppAssetVerifyStatus.DigestMismatch:
                    return SharedAssetErrors.Invalid($"Asset '{entry.Path}' blob digest or size does not match.");
                case AppAssetVerifyStatus.StorageError:
                    return verified.Error?.Status == StatusCodes.Status404NotFound
                        ? SharedAssetErrors.BlobMissing($"Asset blob '{entry.Sha256}' for '{entry.Path}' has not been uploaded.")
                        : SharedAssetErrors.Storage();
            }
        }

        var (indexBytes, indexSha256) = AppReleaseDigest.SerializeAssetIndex(sorted);
        using (var indexStream = new MemoryStream(indexBytes, writable: false))
        {
            var storedIndex = await blobs.PutAsync(key, indexSha256, indexStream, AppReleaseLimits.MaxAssetIndexBytes, cancellationToken).ConfigureAwait(false);
            if (storedIndex is HostingError indexError)
            {
                return indexError;
            }
        }

        var version = SharedAssetDigest.ComputeVersion(sorted);
        var shortVersion = SharedAssetDigest.ShortVersion(version);
        if (existing is not null)
        {
            for (var i = 0; i < existing.Versions.Count; i++)
            {
                var prior = existing.Versions[i];
                if (string.Equals(prior.ShortVersion, shortVersion, StringComparison.Ordinal)
                    && !string.Equals(prior.Version, version, StringComparison.Ordinal))
                {
                    return SharedAssetErrors.Conflict();
                }
            }
        }

        var nextVersion = new SharedAssetVersionRecord(
            version,
            time.GetUtcNow(),
            indexSha256,
            sorted.Length,
            totalBytes);
        var nextVersions = PrependAndCap(existing?.Versions, nextVersion);
        var saved = await store.SaveAsync(key, nextVersions, existing?.UpdatedAt, cancellationToken).ConfigureAwait(false);
        if (saved is not SharedAssetBundleRecord record)
        {
            return saved switch
            {
                HostingError error => error,
                SharedAssetBundleRecord => SharedAssetErrors.Storage(),
            };
        }

        cache.PublishReady(key, record, nextVersion, new AppAssetIndex(sorted));
        var mountedBy = await FindMountingAppsAsync(key, cancellationToken).ConfigureAwait(false);
        return SharedAssetDigest.ToInfo(record, mountedBy ?? []);
    }

    public async ValueTask<SharedAssetBundleInfoResult> RollbackAsync(
        SharedAssetBundleKey key,
        RollbackSharedAssetBundleRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!AppOrigins.IsValidName(key.Name))
        {
            return SharedAssetErrors.Invalid(InvalidNameMessage);
        }

        if (request.Version is not null && !SharedAssetDigest.IsShortOrFullVersion(request.Version))
        {
            return SharedAssetErrors.Invalid("Version must be a 16- or 64-character lowercase hex digest.");
        }

        if (request.ExpectedVersion is not null && !AppOrigins.IsValidVersion(request.ExpectedVersion))
        {
            return SharedAssetErrors.Invalid("Expected version must be a lowercase SHA-256 string.");
        }

        using var guard = sweeper.BeginDeploy(key);
        var existingResult = await store.GetAsync(key, cancellationToken).ConfigureAwait(false);
        if (existingResult is not SharedAssetBundleRecord existing)
        {
            return existingResult switch
            {
                HostingError error => error,
                SharedAssetBundleRecord => SharedAssetErrors.Storage(),
            };
        }

        if (request.ExpectedVersion is not null && !string.Equals(existing.Version, request.ExpectedVersion, StringComparison.Ordinal))
        {
            return SharedAssetErrors.Conflict();
        }

        SharedAssetVersionRecord target;
        if (request.Version is null)
        {
            if (existing.Versions.Count < 2)
            {
                return SharedAssetErrors.NoPreviousVersion();
            }

            target = existing.Versions[1];
        }
        else
        {
            SharedAssetVersionRecord? found = null;
            for (var i = 0; i < existing.Versions.Count; i++)
            {
                if (SharedAssetDigest.MatchesVersion(existing.Versions[i].Version, request.Version))
                {
                    found = existing.Versions[i];
                    break;
                }
            }

            if (found is null)
            {
                return SharedAssetErrors.VersionNotFound();
            }

            target = found;
        }

        var index = await cache.VerifyVersionAsync(key, target, cancellationToken).ConfigureAwait(false);
        if (index is null)
        {
            return SharedAssetErrors.Storage();
        }

        var nextVersions = PrependAndCap(existing.Versions, target);
        var saved = await store.SaveAsync(key, nextVersions, existing.UpdatedAt, cancellationToken).ConfigureAwait(false);
        if (saved is not SharedAssetBundleRecord record)
        {
            return saved switch
            {
                HostingError error => error,
                SharedAssetBundleRecord => SharedAssetErrors.Storage(),
            };
        }

        cache.PublishReady(key, record, target, index);
        var mountedBy = await FindMountingAppsAsync(key, cancellationToken).ConfigureAwait(false);
        return SharedAssetDigest.ToInfo(record, mountedBy ?? []);
    }

    public async ValueTask<DeletedSharedAssetBundleResult> DeleteAsync(SharedAssetBundleKey key, CancellationToken cancellationToken)
    {
        if (!AppOrigins.IsValidName(key.Name))
        {
            return SharedAssetErrors.Invalid(InvalidNameMessage);
        }

        using var guard = sweeper.BeginDeploy(key);
        var existingResult = await store.GetAsync(key, cancellationToken).ConfigureAwait(false);
        if (existingResult is not SharedAssetBundleRecord existing)
        {
            return existingResult switch
            {
                HostingError error => error,
                SharedAssetBundleRecord => SharedAssetErrors.Storage(),
            };
        }

        var mountedBy = await FindMountingAppsAsync(key, cancellationToken).ConfigureAwait(false);
        if (mountedBy is null)
        {
            return SharedAssetErrors.Storage();
        }

        if (mountedBy.Count > 0)
        {
            return SharedAssetErrors.InUse(key.Name, mountedBy);
        }

        var deleted = await store.DeleteAsync(existing, cancellationToken).ConfigureAwait(false);
        if (deleted is HostingError deleteError)
        {
            return deleteError;
        }

        cache.Remove(key);
        var blobsDeleted = await blobs.DeleteAllAsync(key, cancellationToken).ConfigureAwait(false);
        return new DeletedSharedAssetBundleResponse(key.Name, key.Name, blobsDeleted);
    }

    internal async ValueTask<IReadOnlyList<AppAssetEntry>?> ReadAssetIndexAsync(
        SharedAssetBundleKey key,
        string assetIndexSha256,
        CancellationToken cancellationToken)
    {
        var opened = await blobs.OpenAsync(key, assetIndexSha256, 0, null, cancellationToken).ConfigureAwait(false);
        if (opened is not AppBlobContent content)
        {
            return null;
        }

        await using (content.ConfigureAwait(false))
        {
            if (content.Bytes is < 0 or > AppReleaseLimits.MaxAssetIndexBytes)
            {
                return null;
            }

            var capacity = content.Bytes > 0 ? (int)Math.Min(content.Bytes, AppReleaseLimits.MaxAssetIndexBytes) : 256;
            using var buffer = new MemoryStream(capacity);
            await using var bounded = new BoundedReadStream(content.Content, AppReleaseLimits.MaxAssetIndexBytes, leaveOpen: true);
            await bounded.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (bounded.Exceeded)
            {
                return null;
            }

            var span = buffer.TryGetBuffer(out var seg) ? seg.AsSpan() : buffer.ToArray().AsSpan();
            return AppReleaseDigest.DeserializeAssetIndex(span, assetIndexSha256) switch
            {
                IReadOnlyList<AppAssetEntry> entries => entries,
                HostingError => null,
            };
        }
    }

    private async ValueTask<List<string>?> FindMountingAppsAsync(SharedAssetBundleKey key, CancellationToken cancellationToken)
    {
        var loaded = await apps.ListAsync(key.ProjectId, cancellationToken).ConfigureAwait(false);
        if (loaded is not AppReleaseAppRecords records)
        {
            return null;
        }

        var mounting = new List<string>();
        for (var i = 0; i < records.Items.Count; i++)
        {
            var app = records.Items[i];
            if (ManifestMountsBundle(app.Releases[0].Manifest, key.Name))
            {
                mounting.Add(app.Key.Name);
            }
        }

        mounting.Sort(StringComparer.Ordinal);
        return mounting;
    }

    private async ValueTask<Dictionary<string, List<string>>> ReadMountedByProjectAsync(string projectId, CancellationToken cancellationToken)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var loaded = await apps.ListAsync(projectId, cancellationToken).ConfigureAwait(false);
        if (loaded is not AppReleaseAppRecords records)
        {
            return map;
        }

        for (var i = 0; i < records.Items.Count; i++)
        {
            var app = records.Items[i];
            if (app.Releases[0].Manifest is not { ValueKind: JsonValueKind.Object } manifest)
            {
                continue;
            }

            if (!manifest.TryGetProperty("sharedAssets", out var sharedEl) || sharedEl.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var entry in sharedEl.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object
                    || !entry.TryGetProperty("bundle", out var bundleEl)
                    || bundleEl.ValueKind != JsonValueKind.String
                    || bundleEl.GetString() is not { } bundleName)
                {
                    continue;
                }

                if (!map.TryGetValue(bundleName, out var list))
                {
                    list = [];
                    map[bundleName] = list;
                }

                if (!list.Contains(app.Key.Name))
                {
                    list.Add(app.Key.Name);
                }
            }
        }

        foreach (var list in map.Values)
        {
            list.Sort(StringComparer.Ordinal);
        }

        return map;
    }

    private static bool ManifestMountsBundle(JsonElement? manifestJson, string bundleName)
    {
        if (manifestJson is not { ValueKind: JsonValueKind.Object } manifest)
        {
            return false;
        }

        if (!manifest.TryGetProperty("sharedAssets", out var sharedEl) || sharedEl.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var entry in sharedEl.EnumerateArray())
        {
            if (entry.ValueKind == JsonValueKind.Object
                && entry.TryGetProperty("bundle", out var bundleEl)
                && bundleEl.ValueKind == JsonValueKind.String
                && string.Equals(bundleEl.GetString(), bundleName, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static SharedAssetVersionRecord[] PrependAndCap(
        IReadOnlyList<SharedAssetVersionRecord>? existing,
        SharedAssetVersionRecord active)
    {
        var list = new List<SharedAssetVersionRecord>(SharedAssetLimits.MaxVersions) { active };
        if (existing is not null)
        {
            for (var i = 0; i < existing.Count && list.Count < SharedAssetLimits.MaxVersions; i++)
            {
                if (!string.Equals(existing[i].Version, active.Version, StringComparison.Ordinal))
                {
                    list.Add(existing[i]);
                }
            }
        }

        return [.. list];
    }
}
