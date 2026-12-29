using System.Collections.Concurrent;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.SharedAssets;

public sealed partial class SharedAssetBlobSweeper(
    SharedAssetStore store,
    SharedAssetBlobs blobs,
    TimeProvider time,
    ILogger<SharedAssetBlobSweeper> logger)
{
    private const int BlobPageSize = 500;

    private readonly ConcurrentDictionary<string, int> _activeDeploys = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _bundleGates = new(StringComparer.Ordinal);

    public IDisposable BeginDeploy(SharedAssetBundleKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        _activeDeploys.AddOrUpdate(key.Id, 1, static (_, count) => count + 1);
        return new DeployGuard(this, key.Id);
    }

    public bool IsDeployActive(SharedAssetBundleKey key) =>
        key is not null && _activeDeploys.TryGetValue(key.Id, out var count) && count > 0;

    public async ValueTask<HashSet<string>?> CollectKeptBlobsAsync(SharedAssetBundleKey key, CancellationToken cancellationToken)
    {
        var snapshot = await LoadSnapshotAsync(key, cancellationToken).ConfigureAwait(false);
        return snapshot?.InUse;
    }

    public async ValueTask<SharedAssetSweepResult> SweepAllAsync(CancellationToken cancellationToken)
    {
        var all = await store.ListAllAsync(cancellationToken).ConfigureAwait(false);
        if (all is not SharedAssetBundleRecords records)
        {
            return new SharedAssetSweepResult(0, 0, 1);
        }

        var checkedCount = 0;
        var deleted = 0;
        var failed = 0;
        for (var i = 0; i < records.Items.Count; i++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            checkedCount++;
            var result = await SweepBundleAsync(records.Items[i].Key, cancellationToken).ConfigureAwait(false);
            deleted += result.BlobsDeleted;
            failed += result.Failed;
        }

        return new SharedAssetSweepResult(checkedCount, deleted, failed);
    }

    public async ValueTask<SharedAssetSweepResult> SweepBundleAsync(SharedAssetBundleKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (IsDeployActive(key))
        {
            return new SharedAssetSweepResult(1, 0, 0);
        }

        var gate = _bundleGates.GetOrAdd(key.Id, static _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return new SharedAssetSweepResult(1, 0, 0);
        }

        try
        {
            return await SweepBundleLockedAsync(key, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async ValueTask<SharedAssetSweepResult> SweepBundleLockedAsync(SharedAssetBundleKey key, CancellationToken cancellationToken)
    {
        if (IsDeployActive(key))
        {
            return new SharedAssetSweepResult(1, 0, 0);
        }

        var cutoff = time.GetUtcNow() - AppReleaseLimits.BlobGracePeriod;
        var initial = await LoadSnapshotAsync(key, cancellationToken).ConfigureAwait(false);
        if (initial is null)
        {
            return new SharedAssetSweepResult(1, 0, 1);
        }

        var candidates = new List<string>();
        string? cursor = null;
        do
        {
            var listed = await blobs.ListAsync(key, BlobPageSize, cursor, cancellationToken).ConfigureAwait(false);
            if (listed is not AppBlobPage page)
            {
                return new SharedAssetSweepResult(1, 0, 1);
            }

            for (var i = 0; i < page.Items.Count; i++)
            {
                var item = page.Items[i];
                if (item.UpdatedAt <= cutoff && !initial.InUse.Contains(item.Sha256))
                {
                    candidates.Add(item.Sha256);
                }
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null && !cancellationToken.IsCancellationRequested);

        if (candidates.Count == 0 || cancellationToken.IsCancellationRequested || IsDeployActive(key))
        {
            return new SharedAssetSweepResult(1, 0, 0);
        }

        var confirmed = await LoadSnapshotAsync(key, cancellationToken).ConfigureAwait(false);
        if (confirmed is null || confirmed.UpdatedAt != initial.UpdatedAt || IsDeployActive(key))
        {
            return new SharedAssetSweepResult(1, 0, 0);
        }

        var deleted = 0;
        var failed = 0;
        for (var i = 0; i < candidates.Count; i++)
        {
            if (cancellationToken.IsCancellationRequested || IsDeployActive(key))
            {
                break;
            }

            var digest = candidates[i];
            if (confirmed.InUse.Contains(digest))
            {
                continue;
            }

            var latest = await store.GetAsync(key, cancellationToken).ConfigureAwait(false);
            switch (latest)
            {
                case SharedAssetBundleRecord current when current.UpdatedAt == confirmed.UpdatedAt:
                    break;
                case HostingError { Status: 404 } when confirmed.UpdatedAt is null:
                    break;
                case SharedAssetBundleRecord or HostingError:
                    return new SharedAssetSweepResult(1, deleted, failed);
            }

            if (IsDeployActive(key))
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
                    LogDeleteFailed(logger, key.ProjectId, key.Name);
                    break;
            }
        }

        return new SharedAssetSweepResult(1, deleted, failed);
    }

    private sealed record BundleBlobSnapshot(DateTimeOffset? UpdatedAt, HashSet<string> InUse);

    private async ValueTask<BundleBlobSnapshot?> LoadSnapshotAsync(SharedAssetBundleKey key, CancellationToken cancellationToken)
    {
        var loaded = await store.GetAsync(key, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            HostingError { Status: 404 } => new BundleBlobSnapshot(null, new HashSet<string>(StringComparer.Ordinal)),
            HostingError => null,
            SharedAssetBundleRecord record => await LoadRecordSnapshotAsync(key, record, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<BundleBlobSnapshot?> LoadRecordSnapshotAsync(
        SharedAssetBundleKey key,
        SharedAssetBundleRecord record,
        CancellationToken cancellationToken)
    {
        var inUse = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < record.Versions.Count; i++)
        {
            var version = record.Versions[i];
            inUse.Add(version.AssetIndexSha256);
            var index = await ReadIndexAsync(key, version.AssetIndexSha256, cancellationToken).ConfigureAwait(false);
            if (index is null)
            {
                return null;
            }

            for (var j = 0; j < index.Count; j++)
            {
                inUse.Add(index[j].Sha256);
            }
        }

        return new BundleBlobSnapshot(record.UpdatedAt, inUse);
    }

    private async ValueTask<IReadOnlyList<AppAssetEntry>?> ReadIndexAsync(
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

    private void EndDeploy(string bundleId)
    {
        while (true)
        {
            if (!_activeDeploys.TryGetValue(bundleId, out var current))
            {
                return;
            }

            if (current <= 1)
            {
                if (_activeDeploys.TryRemove(new KeyValuePair<string, int>(bundleId, current)))
                {
                    return;
                }
            }
            else if (_activeDeploys.TryUpdate(bundleId, current - 1, current))
            {
                return;
            }
        }
    }

    private sealed class DeployGuard(SharedAssetBlobSweeper owner, string bundleId) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.EndDeploy(bundleId);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to delete orphan shared asset blob for project {ProjectId} bundle {BundleName}.")]
    private static partial void LogDeleteFailed(ILogger logger, string projectId, string bundleName);
}

public sealed partial class SharedAssetBlobSweepService(
    SharedAssetBlobSweeper sweeper,
    TimeProvider time,
    ILogger<SharedAssetBlobSweepService> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, time);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                var result = await sweeper.SweepAllAsync(stoppingToken).ConfigureAwait(false);
                if (result.BlobsDeleted > 0 || result.Failed > 0)
                {
                    LogSweep(logger, result.BundlesChecked, result.BlobsDeleted, result.Failed);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogSweepFailed(logger, ex);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Swept shared asset blobs: checked {Bundles} bundles, deleted {Deleted} blobs, failed {Failed}.")]
    private static partial void LogSweep(ILogger logger, int bundles, int deleted, int failed);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Shared asset blob sweep iteration failed.")]
    private static partial void LogSweepFailed(ILogger logger, Exception exception);
}
