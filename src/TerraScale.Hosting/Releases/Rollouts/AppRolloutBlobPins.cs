using System.Diagnostics;

namespace TerraScale.Hosting;

public sealed record AppRolloutBlobSweepResult(int Deleted, int SkippedPinned, int Failed);

public static class AppRolloutBlobPins
{
    private const int BlobPageSize = 500;

    public static IReadOnlyList<AppReleaseRecord> CollectPinnedReleases(AppRolloutRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        var pinReleaseCount = record.TenantPins?.Releases.Count ?? 0;
        var capacity = record.Releases.Count + record.Previews.Count + (record.Rollout is not null ? 1 : 0) + pinReleaseCount;
        var list = new List<AppReleaseRecord>(capacity);
        var seen = new HashSet<string>(capacity, StringComparer.Ordinal);

        for (var i = 0; i < record.Releases.Count; i++)
        {
            var release = record.Releases[i];
            if (seen.Add(release.Version))
            {
                list.Add(release);
            }
        }

        for (var i = 0; i < record.Previews.Count; i++)
        {
            var release = record.Previews[i].Release;
            if (seen.Add(release.Version))
            {
                list.Add(release);
            }
        }

        if (record.Rollout is { } rollout && seen.Add(rollout.Candidate.Version))
        {
            list.Add(rollout.Candidate);
        }

        if (record.TenantPins is { Releases.Count: > 0 } tenantPins)
        {
            foreach (var release in tenantPins.Releases.Values)
            {
                if (seen.Add(release.Version))
                {
                    list.Add(release);
                }
            }
        }

        return list;
    }

    public static async ValueTask<HashSet<string>?> CollectPinnedDigestsAsync(
        AppKey key,
        AppRolloutRecord record,
        IAppBlobs blobs,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(blobs);

        var pinnedReleases = CollectPinnedReleases(record);
        var digests = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < pinnedReleases.Count; i++)
        {
            var release = pinnedReleases[i];
            if (release.NeedsRedeploy)
            {
                continue;
            }

            if (release.ModuleSha256 is { } moduleSha)
            {
                digests.Add(moduleSha);
            }

            if (release.AssetIndexSha256 is { } indexSha)
            {
                digests.Add(indexSha);
                var indexResult = await ReadAssetIndexAsync(key, indexSha, blobs, cancellationToken).ConfigureAwait(false);
                switch (indexResult)
                {
                    case IReadOnlyList<AppAssetEntry> entries:
                        for (var j = 0; j < entries.Count; j++)
                        {
                            digests.Add(entries[j].Sha256);
                        }
                        break;
                    case HostingError:
                        return null;
                }
            }
        }

        return digests;
    }

    public static async ValueTask<AppRolloutBlobSweepResult> SweepUnusedBlobsAsync(
        AppKey key,
        AppRolloutStore store,
        IAppBlobs blobs,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(blobs);
        ArgumentNullException.ThrowIfNull(time);

        var initial = await LoadPinnedSnapshotAsync(key, store, blobs, cancellationToken).ConfigureAwait(false);
        if (initial is null)
        {
            return new AppRolloutBlobSweepResult(0, 0, 1);
        }

        var cutoff = time.GetUtcNow() - AppReleaseLimits.BlobGracePeriod;
        var candidates = new List<string>();
        var skippedPinned = 0;
        string? cursor = null;

        do
        {
            var listed = await blobs.ListAsync(key, BlobPageSize, cursor, cancellationToken).ConfigureAwait(false);
            if (listed is not AppBlobPage page)
            {
                return new AppRolloutBlobSweepResult(0, skippedPinned, 1);
            }

            for (var i = 0; i < page.Items.Count; i++)
            {
                var item = page.Items[i];
                if (initial.Pinned.Contains(item.Sha256))
                {
                    skippedPinned++;
                    continue;
                }

                if (item.UpdatedAt <= cutoff)
                {
                    candidates.Add(item.Sha256);
                }
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null && !cancellationToken.IsCancellationRequested);

        if (candidates.Count == 0 || cancellationToken.IsCancellationRequested)
        {
            return new AppRolloutBlobSweepResult(0, skippedPinned, 0);
        }

        var confirmed = await LoadPinnedSnapshotAsync(key, store, blobs, cancellationToken).ConfigureAwait(false);
        if (confirmed is null || confirmed.UpdatedAt != initial.UpdatedAt)
        {
            return new AppRolloutBlobSweepResult(0, skippedPinned, 0);
        }

        var deleted = 0;
        var failed = 0;
        for (var i = 0; i < candidates.Count; i++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            var digest = candidates[i];
            if (confirmed.Pinned.Contains(digest))
            {
                skippedPinned++;
                continue;
            }

            var latest = await store.GetAsync(key, cancellationToken).ConfigureAwait(false);
            var unchanged = latest switch
            {
                AppRolloutRecord current => current.UpdatedAt == confirmed.UpdatedAt,
                HostingError { Status: 404 } => confirmed.UpdatedAt is null,
                HostingError => false,
            };
            if (!unchanged)
            {
                break;
            }

            var removed = await blobs.DeleteAsync(key, digest, cancellationToken).ConfigureAwait(false);
            switch (removed)
            {
                case HostingSuccess:
                    deleted++;
                    break;
                case HostingError { Status: 404 }:
                    break;
                case HostingError:
                    failed++;
                    break;
            }
        }

        return new AppRolloutBlobSweepResult(deleted, skippedPinned, failed);
    }

    internal static async ValueTask<AppAssetIndexResult> ReadAssetIndexAsync(
        AppKey key,
        string assetIndexSha256,
        IAppBlobs blobs,
        CancellationToken cancellationToken)
    {
        if (!AppOrigins.IsValidVersion(assetIndexSha256))
        {
            return HostingError.Invalid("Asset index digest must be a lowercase SHA-256 string.");
        }

        var opened = await blobs.OpenAsync(key, assetIndexSha256, 0, null, cancellationToken).ConfigureAwait(false);
        if (opened is HostingError error)
        {
            return error;
        }

        await using var content = opened switch
        {
            AppBlobContent c => c,
            HostingError => throw new UnreachableException(),
        };

        if (content.Bytes > AppReleaseLimits.MaxAssetIndexBytes)
        {
            return HostingError.Storage();
        }

        using var buffer = new MemoryStream((int)Math.Min(content.Bytes, AppReleaseLimits.MaxAssetIndexBytes));
        await using var bounded = new BoundedReadStream(content.Content, AppReleaseLimits.MaxAssetIndexBytes, leaveOpen: true);
        await bounded.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        if (bounded.Exceeded)
        {
            return HostingError.Storage();
        }

        return AppReleaseDigest.DeserializeAssetIndex(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), assetIndexSha256);
    }

    private sealed record PinnedSnapshot(DateTimeOffset? UpdatedAt, HashSet<string> Pinned);

    private static async ValueTask<PinnedSnapshot?> LoadPinnedSnapshotAsync(
        AppKey key,
        AppRolloutStore store,
        IAppBlobs blobs,
        CancellationToken cancellationToken)
    {
        var loaded = await store.GetAsync(key, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            HostingError { Status: 404 } => new PinnedSnapshot(null, new HashSet<string>(StringComparer.Ordinal)),
            HostingError => null,
            AppRolloutRecord record => await CollectPinnedDigestsAsync(key, record, blobs, cancellationToken).ConfigureAwait(false) is { } pinned
                ? new PinnedSnapshot(record.UpdatedAt, pinned)
                : null,
        };
    }
}
