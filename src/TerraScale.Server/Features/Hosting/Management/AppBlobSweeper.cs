using System.Collections.Concurrent;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Observe.Symbols;

namespace TerraScale.Server.Features.Hosting.Management;

public sealed partial class AppBlobSweeper(
    DocumentEngine engine,
    HostingDatabase database,
    AppReleaseStore store,
    AppReleaseService releases,
    IAppBlobs blobs,
    TimeProvider time,
    ILogger<AppBlobSweeper> logger,
    AppRolloutStore? rollouts = null,
    AppSymbolStore? symbols = null,
    IEnumerable<IAppBlobPinSource>? pinSources = null)
{
    private const int AppPageSize = 200;
    private const int BlobPageSize = 500;

    private readonly ConcurrentDictionary<string, int> _activeDeploys = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _appGates = new(StringComparer.Ordinal);
    private readonly IAppBlobPinSource[] _pinSources = pinSources?.ToArray() ?? [];

    public IDisposable BeginDeploy(AppKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        _activeDeploys.AddOrUpdate(key.Id, 1, static (_, count) => count + 1);
        return new DeployGuard(this, key.Id);
    }

    public bool IsDeployActive(AppKey key) =>
        key is not null && _activeDeploys.TryGetValue(key.Id, out var count) && count > 0;

    public async ValueTask<AppBlobSweepResult> SweepAllAsync(CancellationToken cancellationToken)
    {
        var appsChecked = 0;
        var blobsDeleted = 0;
        var failed = 0;
        string? cursor = null;

        do
        {
            var query = new QueryRequest(
                Where: null,
                Sort: [new SortSpec("id")],
                Limit: AppPageSize,
                Cursor: cursor,
                Select: ["project_id", "name"],
                IncludeTotal: false);

            var page = await engine.QueryAsync(database.DatabaseKey, HostingSchema.Apps, query, cancellationToken).ConfigureAwait(false);
            if (page is not QueryResponse response)
            {
                failed++;
                break;
            }

            foreach (var doc in response.Items)
            {
                if (!TryReadKey(doc, out var key))
                {
                    continue;
                }

                appsChecked++;
                var result = await SweepAppAsync(key, cancellationToken).ConfigureAwait(false);
                blobsDeleted += result.BlobsDeleted;
                failed += result.Failed;
            }

            cursor = response.Items.Count == AppPageSize ? response.NextCursor : null;
        }
        while (cursor is not null && !cancellationToken.IsCancellationRequested);

        return new AppBlobSweepResult(appsChecked, blobsDeleted, failed);
    }

    public async ValueTask<AppBlobSweepResult> SweepAppAsync(AppKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (IsDeployActive(key))
        {
            return new AppBlobSweepResult(1, 0, 0);
        }

        var gate = _appGates.GetOrAdd(key.Id, static _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return new AppBlobSweepResult(1, 0, 0);
        }

        try
        {
            return await SweepAppLockedAsync(key, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async ValueTask<AppBlobSweepResult> SweepAppLockedAsync(AppKey key, CancellationToken cancellationToken)
    {
        if (IsDeployActive(key))
        {
            return new AppBlobSweepResult(1, 0, 0);
        }

        var cutoff = time.GetUtcNow() - AppReleaseLimits.BlobGracePeriod;
        var initial = await LoadSnapshotAsync(key, cancellationToken).ConfigureAwait(false);
        if (initial is null)
        {
            return new AppBlobSweepResult(1, 0, 1);
        }

        var candidates = new List<string>();
        string? cursor = null;
        do
        {
            var listed = await blobs.ListAsync(key, BlobPageSize, cursor, cancellationToken).ConfigureAwait(false);
            if (listed is not AppBlobPage page)
            {
                return new AppBlobSweepResult(1, 0, 1);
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
            return new AppBlobSweepResult(1, 0, 0);
        }

        var confirmed = await LoadSnapshotAsync(key, cancellationToken).ConfigureAwait(false);
        if (confirmed is null || confirmed.UpdatedAt != initial.UpdatedAt || IsDeployActive(key))
        {
            return new AppBlobSweepResult(1, 0, 0);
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

            var currentUpdatedAt = await ReadUpdatedAtAsync(key, cancellationToken).ConfigureAwait(false);
            if (!currentUpdatedAt.Valid || currentUpdatedAt.UpdatedAt != confirmed.UpdatedAt || IsDeployActive(key))
            {
                return new AppBlobSweepResult(1, deleted, failed);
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

        return new AppBlobSweepResult(1, deleted, failed);
    }

    private sealed record AppBlobSnapshot(DateTimeOffset? UpdatedAt, HashSet<string> InUse);

    private readonly record struct StampCheck(bool Valid, DateTimeOffset? UpdatedAt);

    private async ValueTask<StampCheck> ReadUpdatedAtAsync(AppKey key, CancellationToken cancellationToken)
    {
        if (rollouts is not null)
        {
            return await rollouts.GetAsync(key, cancellationToken).ConfigureAwait(false) switch
            {
                AppRolloutRecord record => new StampCheck(true, record.UpdatedAt),
                HostingError { Status: 404 } => new StampCheck(true, null),
                HostingError => new StampCheck(false, null),
            };
        }

        return await store.GetAsync(key, cancellationToken).ConfigureAwait(false) switch
        {
            AppReleaseAppRecord record => new StampCheck(true, record.UpdatedAt),
            HostingError { Status: 404 } => new StampCheck(true, null),
            HostingError => new StampCheck(false, null),
        };
    }

    private async ValueTask<AppBlobSnapshot?> LoadSnapshotAsync(AppKey key, CancellationToken cancellationToken)
    {
        DateTimeOffset? updatedAt = null;
        HashSet<string>? inUse = null;
        var keptVersions = new HashSet<string>(StringComparer.Ordinal);

        if (rollouts is not null)
        {
            var loaded = await rollouts.GetAsync(key, cancellationToken).ConfigureAwait(false);
            switch (loaded)
            {
                case HostingError { Status: 404 }:
                    updatedAt = null;
                    inUse = new HashSet<string>(StringComparer.Ordinal);
                    break;
                case HostingError:
                    return null;
                case AppRolloutRecord rolloutRecord:
                    updatedAt = rolloutRecord.UpdatedAt;
                    var pinnedReleases = AppRolloutBlobPins.CollectPinnedReleases(rolloutRecord);
                    for (var i = 0; i < pinnedReleases.Count; i++)
                    {
                        keptVersions.Add(pinnedReleases[i].Version);
                    }

                    var pinnedDigests = await AppRolloutBlobPins.CollectPinnedDigestsAsync(key, rolloutRecord, blobs, cancellationToken).ConfigureAwait(false);
                    if (pinnedDigests is null)
                    {
                        return null;
                    }

                    inUse = pinnedDigests;
                    break;
            }
        }
        else
        {
            var loaded = await store.GetAsync(key, cancellationToken).ConfigureAwait(false);
            switch (loaded)
            {
                case HostingError { Status: 404 }:
                    updatedAt = null;
                    inUse = new HashSet<string>(StringComparer.Ordinal);
                    break;
                case HostingError:
                    return null;
                case AppReleaseAppRecord record:
                    updatedAt = record.UpdatedAt;
                    inUse = new HashSet<string>(StringComparer.Ordinal);
                    for (var i = 0; i < record.Releases.Count; i++)
                    {
                        var release = record.Releases[i];
                        keptVersions.Add(release.Version);
                        if (release.NeedsRedeploy)
                        {
                            continue;
                        }

                        if (release.ModuleSha256 is { } moduleSha)
                        {
                            inUse.Add(moduleSha);
                        }

                        if (release.AssetIndexSha256 is { } indexSha)
                        {
                            inUse.Add(indexSha);
                            var index = await releases.ReadAssetIndexAsync(key, indexSha, cancellationToken).ConfigureAwait(false);
                            switch (index)
                            {
                                case IReadOnlyList<AppAssetEntry> entries:
                                    for (var j = 0; j < entries.Count; j++)
                                    {
                                        inUse.Add(entries[j].Sha256);
                                    }
                                    break;
                                case HostingError:
                                    return null;
                            }
                        }
                    }
                    break;
            }
        }

        if (inUse is null)
        {
            return null;
        }

        if (symbols is not null && keptVersions.Count > 0)
        {
            if (await symbols.ReferencedDigestsAsync(key, keptVersions, cancellationToken).ConfigureAwait(false) is not { } symbolDigests)
            {
                return null;
            }

            inUse.UnionWith(symbolDigests);
        }

        for (var i = 0; i < _pinSources.Length; i++)
        {
            var extra = await _pinSources[i].GetPinnedDigestsAsync(key, keptVersions, cancellationToken).ConfigureAwait(false);
            if (extra is null)
            {
                return null;
            }

            inUse.UnionWith(extra);
        }

        return new AppBlobSnapshot(updatedAt, inUse);
    }

    private void EndDeploy(string appId)
    {
        while (true)
        {
            if (!_activeDeploys.TryGetValue(appId, out var current))
            {
                return;
            }

            if (current <= 1)
            {
                if (_activeDeploys.TryRemove(new KeyValuePair<string, int>(appId, current)))
                {
                    return;
                }
            }
            else if (_activeDeploys.TryUpdate(appId, current - 1, current))
            {
                return;
            }
        }
    }

    private static bool TryReadKey(StoredDocument doc, out AppKey key)
    {
        if (doc.Data.TryGetValue("project_id", out var projectEl) && projectEl.ValueKind == JsonValueKind.String
            && projectEl.GetString() is { } projectId && AppOrigins.IsValidProjectId(projectId)
            && doc.Data.TryGetValue("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
            && nameEl.GetString() is { } name && AppOrigins.IsValidName(name))
        {
            key = new AppKey(projectId, name);
            return true;
        }

        key = null!;
        return false;
    }

    private sealed class DeployGuard(AppBlobSweeper owner, string appId) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.EndDeploy(appId);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to delete orphan blob for project {ProjectId} app {AppName}.")]
    private static partial void LogDeleteFailed(ILogger logger, string projectId, string appName);
}

public sealed partial class AppBlobSweepService(
    AppBlobSweeper sweeper,
    TimeProvider time,
    ILogger<AppBlobSweepService> logger) : BackgroundService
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
                    LogSweep(logger, result.AppsChecked, result.BlobsDeleted, result.Failed);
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Swept app blobs: checked {Apps} apps, deleted {Deleted} blobs, failed {Failed}.")]
    private static partial void LogSweep(ILogger logger, int apps, int deleted, int failed);

    [LoggerMessage(Level = LogLevel.Warning, Message = "App blob sweep iteration failed.")]
    private static partial void LogSweepFailed(ILogger logger, Exception exception);
}
