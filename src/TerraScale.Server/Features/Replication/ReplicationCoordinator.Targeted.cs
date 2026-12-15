using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public readonly record struct TargetedPullResult(long OriginMaxHlc, bool Authoritative)
{
    public static TargetedPullResult Failed => new(-1, false);
}

public sealed partial class ReplicationCoordinator
{
    private readonly Dictionary<string, SharedTargetedPull> _targetedPulls = new(StringComparer.Ordinal);

    public int TargetedPullCount
    {
        get
        {
            lock (_gate)
            {
                return _targetedPulls.Count;
            }
        }
    }

    private const long FutureBookmarkGraceMs = 60_000;

    public static CausalBookmark EffectiveBookmark(CausalBookmark bookmark, Task<TargetedPullResult>? targetedPull) =>
        EffectiveBookmark(bookmark, targetedPull, TimeProvider.System);

    public static CausalBookmark EffectiveBookmark(CausalBookmark bookmark, Task<TargetedPullResult>? targetedPull, TimeProvider timeProvider)
    {
        if (targetedPull is not { IsCompletedSuccessfully: true } done)
        {
            return bookmark;
        }

        var bookmarkPhysicalMs = bookmark.Hlc >> 16;
        if (bookmarkPhysicalMs > timeProvider.GetUtcNow().ToUnixTimeMilliseconds() + FutureBookmarkGraceMs)
        {
            return bookmark;
        }

        var result = done.Result;
        if (result.OriginMaxHlc > 0 && result.OriginMaxHlc < bookmark.Hlc)
        {
            return bookmark with { Hlc = result.OriginMaxHlc };
        }

        return result.OriginMaxHlc == 0 && result.Authoritative ? bookmark with { Hlc = 0 } : bookmark;
    }

    public static bool IsAuthoritativelyAbsent(
        CausalBookmark bookmark,
        Task<TargetedPullResult>? targetedPull,
        TimeProvider timeProvider)
    {
        if (targetedPull is not { IsCompletedSuccessfully: true } done)
        {
            return false;
        }

        var bookmarkPhysicalMs = bookmark.Hlc >> 16;
        if (bookmarkPhysicalMs > timeProvider.GetUtcNow().ToUnixTimeMilliseconds() + FutureBookmarkGraceMs)
        {
            return false;
        }

        var result = done.Result;
        return result.Authoritative && result.OriginMaxHlc >= bookmark.Hlc;
    }

    private TargetedPullLease? AcquireTargetedPull(string databaseKey, CausalBookmark bookmark)
    {
        if (string.Equals(bookmark.OriginNode, _config.NodeId, StringComparison.Ordinal)
            || _discovery.Find(bookmark.OriginNode) is not { } peer)
        {
            return null;
        }

        var key = $"{peer.Node}\n{databaseKey}";
        lock (_gate)
        {
            if (!_targetedPulls.TryGetValue(key, out var shared) || shared.Task.IsCompleted)
            {
                var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
                shared = new SharedTargetedPull(cancellation, _timeProvider.GetTimestamp());
                shared.Task = RunTargetedPullAsync(peer, databaseKey, cancellation.Token);
                _ = shared.Task.ContinueWith(
                    static (_, state) => ((CancellationTokenSource)state!).Dispose(),
                    cancellation,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                _targetedPulls[key] = shared;
            }

            shared.Users++;
            return new TargetedPullLease(this, key, shared);
        }
    }

    private void ReleaseTargetedPull(string key, SharedTargetedPull shared)
    {
        var cancel = false;
        lock (_gate)
        {
            shared.Users--;
            if (shared.Users <= 0)
            {
                cancel = !shared.Task.IsCompleted;
                if (_targetedPulls.TryGetValue(key, out var current) && ReferenceEquals(current, shared))
                {
                    _targetedPulls.Remove(key);
                }
            }
        }

        if (cancel)
        {
            shared.Cancel();
        }
    }

    private async Task<TargetedPullResult> RunTargetedPullAsync(PeerDescriptor peer, string databaseKey, CancellationToken cancellationToken)
    {
        await Task.Yield();
        try
        {
            if (PlatformReplication.IsStore(databaseKey))
            {
                return await RunPlatformTargetedPullAsync(peer, databaseKey, cancellationToken);
            }

            if (string.Equals(databaseKey, FileCatalogStore.BookmarkDatabaseKey, StringComparison.Ordinal))
            {
                _ = await SyncPeerFilesLockedAsync(peer, forceRefreshCursor: true, cancellationToken);
                return TargetedPullResult.Failed;
            }

            if (!await IsLocalRegionAllowedAsync(databaseKey, cancellationToken)
                || !await IsRegionAllowedForPeerAsync(databaseKey, peer.Region, cancellationToken))
            {
                return TargetedPullResult.Failed;
            }

            if (!HoldsCopy(databaseKey))
            {
                _ = await PullDatabaseAsync(peer, SystemStore.SystemDb, highWaterHint: -1, cancellationToken);
                await SharedCatchUp(databaseKey).WaitAsync(cancellationToken);
                return TargetedPullResult.Failed;
            }

            var target = await PullDatabaseAsync(peer, databaseKey, highWaterHint: -1, cancellationToken);
            return target.CaughtUp
                ? new TargetedPullResult(target.OriginMaxHlc, target.Authoritative)
                : TargetedPullResult.Failed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return TargetedPullResult.Failed;
        }
    }

    private sealed class SharedTargetedPull(CancellationTokenSource cancellation, long startedAt)
    {
        private readonly Lock _cancelGate = new();

        public long StartedAt { get; } = startedAt;

        public Task<TargetedPullResult> Task { get; set; } = System.Threading.Tasks.Task.FromResult(TargetedPullResult.Failed);

        public int Users { get; set; }

        public void Cancel()
        {
            lock (_cancelGate)
            {
                if (Task.IsCompleted)
                {
                    return;
                }

                try
                {
                    cancellation.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
            }
        }
    }

    private sealed class TargetedPullLease(ReplicationCoordinator owner, string key, SharedTargetedPull shared) : IDisposable
    {
        private int _disposed;

        public long StartedAt => shared.StartedAt;

        public Task<TargetedPullResult> Task => shared.Task;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.ReleaseTargetedPull(key, shared);
            }
        }
    }
}
