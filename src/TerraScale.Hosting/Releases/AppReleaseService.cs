using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace TerraScale.Hosting;

public sealed partial class AppReleaseService(
    AppReleaseStore store,
    IAppBlobs blobs,
    AppOrigins origins,
    ResolveAppLimits resolveLimits,
    AppPreflight preflight,
    TimeProvider time,
    ILogger<AppReleaseService> logger,
    AppModuleWarm? warm = null)
{
    private static readonly HostingError InvalidName = HostingError.Invalid(
        "Use 1–32 lowercase letters, digits or hyphens. Start with a letter and end with a letter or digit.");

    private readonly ConcurrentDictionary<string, BlobTracker> _trackers = new(StringComparer.Ordinal);

    public async ValueTask<HostedReleaseListResult> ListAsync(string projectId, CancellationToken cancellationToken) =>
        await store.ListAsync(projectId, cancellationToken).ConfigureAwait(false) switch
        {
            AppReleaseAppRecords records => new HostedReleaseAppList(records.Items.Select(Describe).ToArray()),
            HostingError error => error,
        };

    public async ValueTask<HostedReleaseAppResult> GetAsync(AppKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!AppOrigins.IsValidName(key.Name))
        {
            return InvalidName;
        }

        return Describe(await store.GetAsync(key, cancellationToken).ConfigureAwait(false));
    }

    public async ValueTask<AppBlobMissingResult> MissingBlobsAsync(
        AppKey key,
        IReadOnlyList<string> digests,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!AppOrigins.IsValidName(key.Name))
        {
            return InvalidName;
        }

        if (digests is null)
        {
            return HostingError.Invalid("Supply a list of SHA-256 digests.");
        }

        if (digests.Count > AppPlatformLimits.MaxAssets + 1)
        {
            return HostingError.Invalid($"Check at most {AppPlatformLimits.MaxAssets + 1} digests per request.");
        }

        if (digests.Count == 0)
        {
            return Array.Empty<string>();
        }

        var unique = new HashSet<string>(digests.Count, StringComparer.Ordinal);
        for (var i = 0; i < digests.Count; i++)
        {
            var digest = digests[i];
            if (!AppOrigins.IsValidVersion(digest))
            {
                return HostingError.Invalid("All digests must be lowercase SHA-256 strings.");
            }
            unique.Add(digest);
        }

        var requested = unique.ToArray();
        var result = await blobs.MissingAsync(key, requested, cancellationToken).ConfigureAwait(false);
        if (result is IReadOnlyList<string> missing)
        {
            var missingSet = new HashSet<string>(missing, StringComparer.Ordinal);
            var tracker = GetTracker(key);
            var now = time.GetUtcNow();
            for (var i = 0; i < requested.Length; i++)
            {
                if (!missingSet.Contains(requested[i]))
                {
                    tracker.Touch(requested[i], now);
                }
            }
        }

        return result;
    }

    public ValueTask<AppBlobResult> PutBlobAsync(
        AppKey key,
        string sha256,
        Stream content,
        long maxBytes,
        CancellationToken cancellationToken) =>
        PutBlobAsync(key, sha256, content, maxBytes, gzip: false, maxBytes, cancellationToken);

    public async ValueTask<AppBlobResult> PutBlobAsync(
        AppKey key,
        string sha256,
        Stream content,
        long maxBytes,
        bool gzip,
        long maxEncodedBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(content);
        if (!AppOrigins.IsValidName(key.Name))
        {
            return InvalidName;
        }

        if (!AppOrigins.IsValidVersion(sha256))
        {
            return HostingError.Invalid("Blob digest must be a lowercase SHA-256 string.");
        }

        if (maxBytes is <= 0 or > AppPlatformLimits.MaxAssetBundleBytes || maxEncodedBytes <= 0)
        {
            return HostingError.Invalid("Invalid blob size limit.");
        }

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
            return new HostingError(413, "blob_too_large", $"The blob exceeds the maximum allowed size of {maxBytes} bytes.");
        }

        if (invalidGzip)
        {
            if (stored is AppBlob)
            {
                await blobs.DeleteAsync(key, sha256, CancellationToken.None).ConfigureAwait(false);
            }
            return HostingError.Invalid("The gzip upload stream is malformed.");
        }

        if (stored is AppBlob)
        {
            GetTracker(key).Touch(sha256, time.GetUtcNow());
        }

        return stored;
    }

    public async ValueTask<HostedReleaseAppResult> CreateReleaseAsync(
        AppKey key,
        CreateAppReleaseRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(request);
        if (!AppOrigins.IsValidName(key.Name))
        {
            return InvalidName;
        }

        if (request.CreateOnly && request.ExpectedVersion is not null)
        {
            return HostingError.Invalid("Choose either create-only deployment or an expected version.");
        }

        if (request.ExpectedVersion is not null && !AppOrigins.IsValidVersion(request.ExpectedVersion))
        {
            return HostingError.Invalid("Expected version must be a lowercase SHA-256 digest.");
        }

        if (!AppOrigins.IsValidVersion(request.Module))
        {
            return HostingError.Invalid("Module digest must be a lowercase SHA-256 string.");
        }

        if (request.Manifest.ValueKind != JsonValueKind.Object)
        {
            return HostingError.Invalid("Manifest must be a JSON object.");
        }

        var (sortedAssets, assetBytes, assetError) = AppReleaseDigest.ValidateAssets(request.Assets);
        if (assetError is not null)
        {
            return assetError;
        }

        var limits = await resolveLimits(key.ProjectId, cancellationToken).ConfigureAwait(false);
        var manifestOutcome = AppManifestReader.Read(request.Manifest, limits);
        if (manifestOutcome is HostingError manifestError)
        {
            return manifestError;
        }

        var manifest = manifestOutcome switch
        {
            AppManifest parsed => parsed,
            HostingError => throw new UnreachableException(),
        };

        if (!string.Equals(manifest.Name, key.Name, StringComparison.Ordinal))
        {
            return HostingError.Invalid($"Manifest name '{manifest.Name}' must match the app name '{key.Name}' in the URL.");
        }

        var version = AppReleaseDigest.ComputeVersion(request.Module, request.Manifest, sortedAssets);
        var existingResult = await store.GetAsync(key, cancellationToken).ConfigureAwait(false);
        AppReleaseAppRecord? current = null;
        switch (existingResult)
        {
            case AppReleaseAppRecord found when request.CreateOnly:
                return new HostingError(409, "app_already_exists", "Choose a new app name or deploy from the existing app.");
            case AppReleaseAppRecord found when request.ExpectedVersion is not null && request.ExpectedVersion != found.Version:
                return HostingError.Conflict();
            case AppReleaseAppRecord found:
                current = found;
                break;
            case HostingError { Status: 404 } when request.ExpectedVersion is not null:
                return HostingError.Conflict();
            case HostingError { Status: 404 }:
                var listResult = await store.ListAsync(key.ProjectId, cancellationToken).ConfigureAwait(false);
                if (listResult is HostingError listError)
                {
                    return listError;
                }
                if (listResult is AppReleaseAppRecords list && list.Items.Count >= limits.MaxApps)
                {
                    return new HostingError(409, "app_limit", $"A project can host up to {limits.MaxApps} apps.");
                }
                current = null;
                break;
            case HostingError error:
                return error;
        }

        if (current is not null && current.Version == version && !current.NeedsRedeploy)
        {
            return Describe(current);
        }

        var tracker = GetTracker(key);
        var now = time.GetUtcNow();
        var requiredDigests = CollectRequiredDigests(request.Module, sortedAssets);
        tracker.TouchAll(requiredDigests, now);

        var missingResult = await blobs.MissingAsync(key, requiredDigests, cancellationToken).ConfigureAwait(false);
        switch (missingResult)
        {
            case IReadOnlyList<string> missing when missing.Count > 0:
                tracker.RemoveAll(missing);
                return MissingBlobsError(missing);
            case IReadOnlyList<string>:
                break;
            case HostingError error:
                return error;
        }

        var moduleCheck = await VerifyModuleBlobAsync(key, request.Module, cancellationToken).ConfigureAwait(false);
        if (moduleCheck.Error is { } moduleError)
        {
            return moduleError;
        }

        var previous = current?.Releases ?? [];
        var existingRelease = previous.FirstOrDefault(item => item.Version == version && !item.NeedsRedeploy);
        AppReleaseRecord release;
        if (existingRelease is not null)
        {
            if (existingRelease.AssetIndexSha256 is { } existingIndex)
            {
                tracker.Touch(existingIndex, now);
            }
            release = existingRelease;
        }
        else
        {
            string? assetIndexSha256 = null;
            if (sortedAssets.Length > 0)
            {
                var (indexBytes, indexDigest) = AppReleaseDigest.SerializeAssetIndex(sortedAssets);
                if (indexBytes.Length > AppReleaseLimits.MaxAssetIndexBytes)
                {
                    return HostingError.Invalid($"The asset index exceeds {AppReleaseLimits.MaxAssetIndexBytes} bytes.");
                }

                await using var indexStream = new MemoryStream(indexBytes, writable: false);
                var indexPut = await blobs.PutAsync(key, indexDigest, indexStream, AppReleaseLimits.MaxAssetIndexBytes, cancellationToken).ConfigureAwait(false);
                if (indexPut is HostingError indexError)
                {
                    return indexError;
                }

                tracker.Touch(indexDigest, now);
                assetIndexSha256 = indexDigest;
            }

            release = new AppReleaseRecord(
                Version: version,
                CreatedAt: now,
                ModuleSha256: request.Module,
                ModuleBytes: moduleCheck.Bytes,
                Manifest: request.Manifest.Clone(),
                AssetIndexSha256: assetIndexSha256,
                AssetCount: sortedAssets.Length,
                AssetBytes: assetBytes,
                NeedsRedeploy: false);
        }

        var source = new AppModuleSource(key, version, request.Module, manifest);
        if (await RunWarmAndPreflightAsync(source, cancellationToken).ConfigureAwait(false) is HostingError preflightError)
        {
            return preflightError;
        }

        AppReleaseRecord[] next = [release, .. previous.Where(item => item.Version != version).Take(AppReleaseLimits.MaxReleases - 1)];
        var saved = await store.SaveAsync(key, next, current?.UpdatedAt, cancellationToken).ConfigureAwait(false);
        if (saved is AppReleaseAppRecord savedRecord)
        {
            await TrackEvictedAndCleanupAsync(key, previous, savedRecord.Releases, tracker, cancellationToken).ConfigureAwait(false);
        }

        return Describe(saved);
    }

    public async ValueTask<HostedReleaseAppResult> RollbackAsync(
        AppKey key,
        RollbackAppRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(request);
        if (!AppOrigins.IsValidName(key.Name))
        {
            return InvalidName;
        }

        if ((request.Version is not null && !AppOrigins.IsValidVersion(request.Version))
            || (request.ExpectedVersion is not null && !AppOrigins.IsValidVersion(request.ExpectedVersion)))
        {
            return HostingError.Invalid("Use the full lowercase SHA-256 version from the release history.");
        }

        var loaded = await store.GetAsync(key, cancellationToken).ConfigureAwait(false);
        if (loaded is HostingError loadError)
        {
            return loadError;
        }

        var current = loaded switch
        {
            AppReleaseAppRecord record => record,
            HostingError => throw new InvalidOperationException(),
        };

        if (request.ExpectedVersion is not null && request.ExpectedVersion != current.Version)
        {
            return HostingError.Conflict();
        }

        var target = request.Version is null
            ? current.Releases.ElementAtOrDefault(1)
            : current.Releases.FirstOrDefault(item => item.Version == request.Version);
        if (target is null)
        {
            return request.Version is null
                ? new HostingError(409, "no_previous_release", "This app has no previous release.")
                : HostingError.Missing();
        }

        if (target.NeedsRedeploy || target.ModuleSha256 is null || target.Manifest is not { } manifestJson)
        {
            return new HostingError(409, "needs_redeploy", "This release must be redeployed to the current format before rollback.");
        }

        if (target.Version == current.Version)
        {
            return Describe(current);
        }

        var tracker = GetTracker(key);
        var now = time.GetUtcNow();
        var required = target.AssetIndexSha256 is { } idx
            ? new[] { target.ModuleSha256, idx }
            : [target.ModuleSha256];
        tracker.TouchAll(required, now);

        var missingResult = await blobs.MissingAsync(key, required, cancellationToken).ConfigureAwait(false);
        switch (missingResult)
        {
            case IReadOnlyList<string> missing when missing.Count > 0:
                return HostingError.Missing();
            case IReadOnlyList<string>:
                break;
            case HostingError error:
                return error;
        }

        var limits = await resolveLimits(key.ProjectId, cancellationToken).ConfigureAwait(false);
        var manifestOutcome = AppManifestReader.Read(manifestJson, limits);
        if (manifestOutcome is HostingError manifestError)
        {
            return manifestError;
        }

        var manifest = manifestOutcome switch
        {
            AppManifest parsed => parsed,
            HostingError => throw new InvalidOperationException(),
        };

        var source = new AppModuleSource(key, target.Version, target.ModuleSha256, manifest);
        if (await RunWarmAndPreflightAsync(source, cancellationToken).ConfigureAwait(false) is HostingError preflightError)
        {
            return preflightError;
        }

        AppReleaseRecord[] next = [target, .. current.Releases.Where(item => item.Version != target.Version).Take(AppReleaseLimits.MaxReleases - 1)];
        var saved = await store.SaveAsync(key, next, current.UpdatedAt, cancellationToken).ConfigureAwait(false);
        return Describe(saved);
    }

    public async ValueTask<HostingResult> DeleteAsync(AppKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!AppOrigins.IsValidName(key.Name))
        {
            return InvalidName;
        }

        var existing = await store.GetAsync(key, cancellationToken).ConfigureAwait(false);
        if (existing is HostingError error)
        {
            return error;
        }

        var record = existing switch
        {
            AppReleaseAppRecord found => found,
            HostingError => throw new InvalidOperationException(),
        };

        var digests = await CollectReleaseBlobsAsync(key, record.Releases, cancellationToken).ConfigureAwait(false);
        if (await store.DeleteAsync(record, cancellationToken).ConfigureAwait(false) is HostingError deleteError)
        {
            return deleteError;
        }

        _trackers.TryRemove(key.Id, out _);
        if (digests is not null)
        {
            foreach (var digest in digests)
            {
                if (await blobs.DeleteAsync(key, digest, CancellationToken.None).ConfigureAwait(false) is HostingError)
                {
                    CleanupFailed(logger);
                }
            }
        }

        return new HostingSuccess();
    }

    private HostedReleaseAppResult Describe(AppReleaseAppRecordResult result) => result switch
    {
        AppReleaseAppRecord record => Describe(record),
        HostingError error => error,
    };

    private HostedReleaseAppInfo Describe(AppReleaseAppRecord record)
    {
        var releases = new HostedReleaseInfo[record.Releases.Count];
        for (var i = 0; i < record.Releases.Count; i++)
        {
            var item = record.Releases[i];
            releases[i] = new HostedReleaseInfo(
                item.Version,
                item.CreatedAt,
                item.ModuleSha256,
                item.ModuleBytes,
                item.Manifest,
                item.AssetIndexSha256,
                item.AssetCount,
                item.AssetBytes,
                item.NeedsRedeploy);
        }

        return new HostedReleaseAppInfo(
            record.Key.ProjectId,
            record.Key.Name,
            origins.Url(record.Key),
            record.Version,
            record.UpdatedAt,
            record.NeedsRedeploy,
            releases);
    }
}
