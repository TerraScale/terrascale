using System.Collections.Concurrent;
using TerraScale.Engine;

namespace TerraScale.Server.Features.Replication;

public readonly record struct GateOpen(string DatabaseKey);

public readonly record struct GateCatchingUp(string DatabaseKey);

public readonly record struct GateStale(string DatabaseKey);

public readonly record struct GateUnavailable(string DatabaseKey);

public readonly record struct GateMissing(string DatabaseKey);

public readonly union ReadGateOutcome(GateOpen, GateCatchingUp, GateStale, GateUnavailable, GateMissing);

public sealed partial class ReplicationCoordinator
{
    public static readonly TimeSpan CatchUpBound = TimeSpan.FromSeconds(60);

    public static readonly TimeSpan CatchUpRetryDelay = TimeSpan.FromSeconds(10);

    public static readonly TimeSpan MissingCopyRetryDelay = TimeSpan.FromSeconds(1);

    public static readonly TimeSpan SmallFetchWaitLimit = TimeSpan.FromSeconds(10);

    public const int MaxConcurrentCatchUps = 8;

    public const int MaxBackgroundCatchUps = 4;

    private readonly SemaphoreSlim _catchUpSlots = new(MaxConcurrentCatchUps, MaxConcurrentCatchUps);
    private readonly SemaphoreSlim _backgroundSlots = new(MaxBackgroundCatchUps, MaxBackgroundCatchUps);
    private readonly ConcurrentDictionary<string, Task<ReadGateOutcome>> _catchUps = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, FailingCatchUp> _failing = new(StringComparer.Ordinal);
    private readonly Lock _failingLock = new();
    private long _backupsSkipped;

    public ReadGateOutcome CheckReadGate(string databaseKey)
    {
        if (Volatile.Read(ref _startupFailure) is not null && IsTenantKey(databaseKey))
        {
            return new GateUnavailable(databaseKey);
        }

        if (!IsTenantKey(databaseKey))
        {
            return new GateOpen(databaseKey);
        }

        if (!CatalogCurrent)
        {
            return new GateCatchingUp(databaseKey);
        }

        var view = _index.Peek(databaseKey);
        if (!HoldsCopy(view, databaseKey) || IsRestoreEpochBehind(databaseKey))
        {
            return new GateCatchingUp(databaseKey);
        }

        if (view.Behind.Length == 0)
        {
            return Verified(new GateOpen(databaseKey));
        }

        TriggerBackgroundCatchUp(databaseKey);
        return new GateStale(databaseKey);
    }

    public async ValueTask<ReadGateOutcome> PassReadGateAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _startupFailure) is not null && IsTenantKey(databaseKey))
        {
            return new GateUnavailable(databaseKey);
        }

        if (!CatalogCurrent)
        {
            return new GateCatchingUp(databaseKey);
        }

        if (FoundMissing(databaseKey))
        {
            return new GateMissing(databaseKey);
        }

        var outcome = await PassCatalogGateAsync(databaseKey, cancellationToken);
        return outcome switch
        {
            GateOpen open when HoldsCopy(databaseKey) => Verified(open),
            GateOpen open => open,
            GateCatchingUp catchingUp => catchingUp,
            GateStale stale => stale,
            GateUnavailable unavailable => unavailable,
            GateMissing missing => missing,
        };
    }

    private ReadGateOutcome Verified(GateOpen open) => Unverified() ? new GateStale(open.DatabaseKey) : open;

    private async ValueTask<ReadGateOutcome> PassCatalogGateAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetTimestamp();
        if (_failing.TryGetValue(databaseKey, out var failing) && now < failing.NextRetry)
        {
            return AfterFailure(databaseKey, failing, now);
        }

        if (HoldsCopy(databaseKey))
        {
            if (!IsRestoreEpochBehind(databaseKey))
            {
                TriggerBackgroundCatchUp(databaseKey);
                return new GateStale(databaseKey);
            }

            return await WaitCatchUpAsync(databaseKey, cancellationToken);
        }

        var recorded = await CheckRecordedAsync(databaseKey, cancellationToken);
        return recorded switch
        {
            DatabaseRecorded => await WaitCatchUpAsync(databaseKey, cancellationToken),
            DatabaseUnrecorded => new GateOpen(databaseKey),
            StorageFailure => new GateUnavailable(databaseKey),
        };
    }

    private async ValueTask<ReadGateOutcome> WaitCatchUpAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var catchUp = SharedCatchUp(databaseKey);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var finished = await Task.WhenAny(catchUp, Task.Delay(_config.BookmarkWaitTimeout, _timeProvider, wait.Token));
        if (!ReferenceEquals(finished, catchUp) && _smallFetches.ContainsKey(databaseKey) && SmallFetchWaitLimit > _config.BookmarkWaitTimeout)
        {
            finished = await Task.WhenAny(catchUp, Task.Delay(SmallFetchWaitLimit - _config.BookmarkWaitTimeout, _timeProvider, wait.Token));
        }

        await wait.CancelAsync();
        cancellationToken.ThrowIfCancellationRequested();
        if (ReferenceEquals(finished, catchUp))
        {
            return await catchUp;
        }

        return _failing.TryGetValue(databaseKey, out var failed)
            ? AfterFailure(databaseKey, failed, _timeProvider.GetTimestamp())
            : new GateCatchingUp(databaseKey);
    }

    public async Task CatchUpLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(_config.AntiEntropyInterval, _timeProvider);
        do
        {
            var hydrated = _active.DrainCatchUp();
            for (var i = 0; i < hydrated.Count; i++)
            {
                await StartBackgroundAsync(hydrated[i], PullHydratedAsync, cancellationToken);
            }

            var now = _timeProvider.GetTimestamp();
            foreach (var databaseKey in _index.BehindKeys)
            {
                await StartDueAsync(databaseKey, now, cancellationToken);
            }

            var unfinished = _unfinished.Keys();
            for (var i = 0; i < unfinished.Count; i++)
            {
                await StartDueAsync(unfinished[i], now, cancellationToken);
            }
        }
        while (await timer.WaitForNextTickAsync(cancellationToken));
    }

    private async ValueTask StartDueAsync(string databaseKey, long now, CancellationToken cancellationToken)
    {
        if (!_catchUps.ContainsKey(databaseKey) && (!_failing.TryGetValue(databaseKey, out var failing) || now >= failing.NextRetry))
        {
            await StartBackgroundAsync(databaseKey, static (self, key) => self.SharedCatchUp(key), cancellationToken);
        }
    }

    private async ValueTask StartBackgroundAsync(string databaseKey, Func<ReplicationCoordinator, string, Task> run, CancellationToken cancellationToken)
    {
        await _backgroundSlots.WaitAsync(cancellationToken);
        _ = run(this, databaseKey).ContinueWith(static (_, slots) => ((SemaphoreSlim)slots!).Release(), _backgroundSlots, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private static async Task PullHydratedAsync(ReplicationCoordinator self, string databaseKey)
    {
        var peers = await self.FilterPeersForDatabaseAsync(databaseKey, self._discovery.GetPeers(), self._shutdown.Token);
        for (var i = 0; i < peers.Count; i++)
        {
            if (self._discovery.IsReachable(peers[i].Node)
                && (await self.PullDatabaseAsync(peers[i], databaseKey, highWaterHint: -1, self._shutdown.Token)).CaughtUp)
            {
                self._index.RemoveBehind(databaseKey, peers[i].Node);
            }
        }
    }

    private ReadGateOutcome AfterFailure(string databaseKey, FailingCatchUp failing, long now)
    {
        var view = _index.Peek(databaseKey);
        var expired = _timeProvider.GetElapsedTime(failing.FirstFailure, now) >= CatchUpBound;
        if (!HoldsCopy(view, databaseKey))
        {
            return OnlyUnreachable(view.Behind) ? new GateUnavailable(databaseKey) : new GateCatchingUp(databaseKey);
        }

        if (!IsRestoreEpochBehind(databaseKey) || expired || OnlyUnreachable(view.Behind))
        {
            return new GateStale(databaseKey);
        }

        return new GateCatchingUp(databaseKey);
    }

    private bool IsRestoreEpochBehind(string databaseKey) =>
        HasAwaitingAdoption(databaseKey) || HasAnyPendingTie(databaseKey);

    private void TriggerBackgroundCatchUp(string databaseKey)
    {
        if (_catchUps.ContainsKey(databaseKey))
        {
            return;
        }

        var now = _timeProvider.GetTimestamp();
        if (_failing.TryGetValue(databaseKey, out var failing) && now < failing.NextRetry)
        {
            return;
        }

        if (_backgroundSlots.Wait(0))
        {
            _ = SharedCatchUp(databaseKey).ContinueWith(
                static (_, slots) => ((SemaphoreSlim)slots!).Release(),
                _backgroundSlots,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private bool OnlyUnreachable(string[] behind)
    {
        for (var i = 0; i < behind.Length; i++)
        {
            if (_discovery.IsReachable(behind[i]))
            {
                return false;
            }
        }

        return true;
    }

    private bool HoldsCopy(string databaseKey) => HoldsCopy(_index.Peek(databaseKey), databaseKey);

    private bool HoldsCopy(ChangeIndexView view, string databaseKey) =>
        !_unfinished.Contains(databaseKey) && ((view.Held && view.Cold) || _engine.DatabaseExists(databaseKey));

    private Task<ReadGateOutcome> SharedCatchUp(string databaseKey)
    {
        while (true)
        {
            if (_catchUps.TryGetValue(databaseKey, out var running))
            {
                return running;
            }

            var done = new TaskCompletionSource<ReadGateOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_catchUps.TryAdd(databaseKey, done.Task))
            {
                _ = RunSharedCatchUpAsync(databaseKey, done);
                return done.Task;
            }
        }
    }

    private async Task RunSharedCatchUpAsync(string databaseKey, TaskCompletionSource<ReadGateOutcome> done)
    {
        var token = _shutdown.Token;
        try
        {
            await _catchUpSlots.WaitAsync(token);
            try
            {
                var outcome = HoldsCopy(databaseKey)
                    ? await CatchUpHeldAsync(databaseKey, token)
                    : await FetchMissingAsync(databaseKey, token);
                _catchUps.TryRemove(new KeyValuePair<string, Task<ReadGateOutcome>>(databaseKey, done.Task));
                done.TrySetResult(outcome);
            }
            finally
            {
                _catchUpSlots.Release();
            }
        }
        catch (Exception ex)
        {
            _catchUps.TryRemove(new KeyValuePair<string, Task<ReadGateOutcome>>(databaseKey, done.Task));
            if (ex is not OperationCanceledException || !token.IsCancellationRequested)
            {
                LogCatchUpCrashed(_logger, databaseKey, ex);
            }

            done.TrySetException(ex);
        }
    }

    private async ValueTask<ReadGateOutcome> CatchUpHeldAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var caughtUp = await CatchUpBehindAsync(databaseKey, cancellationToken);
        RecordCatchUp(databaseKey, caughtUp);
        if (!caughtUp && _failing.TryGetValue(databaseKey, out var failing))
        {
            return AfterFailure(databaseKey, failing, _timeProvider.GetTimestamp());
        }

        return _index.Peek(databaseKey).Behind.Length == 0
            ? new GateOpen(databaseKey)
            : !IsRestoreEpochBehind(databaseKey)
                ? new GateStale(databaseKey)
                : new GateCatchingUp(databaseKey);
    }

    private void RecordCatchUp(string databaseKey, bool caughtUp)
    {
        if (caughtUp)
        {
            ClearFailing(databaseKey);
            return;
        }

        var now = _timeProvider.GetTimestamp();
        var delay = HoldsCopy(databaseKey) ? CatchUpRetryDelay : MissingCopyRetryDelay;
        var retry = now + (long)(delay.TotalSeconds * _timeProvider.TimestampFrequency);
        var behind = 0;
        var firstFailure = false;
        var stalled = false;
        lock (_failingLock)
        {
            behind = _index.Peek(databaseKey).Behind.Length;
            if (behind == 0)
            {
                _failing.TryRemove(databaseKey, out _);
                return;
            }

            var failing = _failing.AddOrUpdate(
                databaseKey,
                static (_, state) => new FailingCatchUp(state.Now, state.Retry),
                static (_, current, state) => current with { NextRetry = state.Retry },
                (Now: now, Retry: retry));
            firstFailure = failing.FirstFailure == now;
            stalled = !failing.Stalled
                && _timeProvider.GetElapsedTime(failing.FirstFailure, now) >= _config.StalledAfter
                && !OnlyUnreachable(_index.Peek(databaseKey).Behind);
            if (stalled)
            {
                _failing[databaseKey] = failing with { Stalled = true };
            }
        }

        if (firstFailure)
        {
            LogCatchUpFailing(_logger, databaseKey, behind);
        }

        if (stalled)
        {
            LogCatchUpStalled(_logger, databaseKey, (long)_config.StalledAfter.TotalSeconds, behind);
        }
    }

    private void ClearFailing(string databaseKey)
    {
        lock (_failingLock)
        {
            _failing.TryRemove(databaseKey, out _);
        }
    }

    private async ValueTask<bool> CatchUpBehindAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (IsTenantKey(databaseKey) && !await IsLocalRegionAllowedAsync(databaseKey, cancellationToken))
        {
            _index.Remove(databaseKey);
            return true;
        }

        var behind = _index.Peek(databaseKey).Behind;
        var caughtUp = true;
        for (var i = 0; i < behind.Length; i++)
        {
            var holder = _discovery.Find(behind[i]) ?? _index.GetPeer(behind[i])?.Descriptor;
            if (holder is not null && IsTenantKey(databaseKey) && !await IsRegionAllowedForPeerAsync(databaseKey, holder.Region, cancellationToken))
            {
                _index.RemoveBehind(databaseKey, holder.Node);
                continue;
            }

            if (await HasEverythingOfRetiredAsync(behind[i], databaseKey, cancellationToken))
            {
                _index.RemoveBehind(databaseKey, behind[i]);
                continue;
            }

            caughtUp &= holder is not null
                && _discovery.IsReachable(holder.Node)
                && await CatchUpFromPeerAsync(holder, databaseKey, cancellationToken);
        }

        return caughtUp;
    }

    private async ValueTask<bool> CatchUpFromPeerAsync(PeerDescriptor peer, string databaseKey, CancellationToken cancellationToken)
    {
        var answered = await _client.GetChangeIndexAsync(peer, ChangeIndexQuery.ForKey(databaseKey), cancellationToken);
        var caughtUp = answered switch
        {
            ChangeIndexPage { Rows.Count: 0 } => true,
            ChangeIndexPage page => await CatchUpRowAsync(peer, databaseKey, page.Rows[0], cancellationToken),
            PeerUnreachable unreachable => NoteUnreachable(peer, unreachable) is not null,
            PeerRejected { StatusCode: StatusCodes.Status404NotFound or StatusCodes.Status503ServiceUnavailable } => await CatchUpRowAsync(peer, databaseKey, null, cancellationToken),
            PeerRejected rejected => NoteRejected(peer, rejected) is not null,
        };
        if (caughtUp)
        {
            _index.RemoveBehind(databaseKey, peer.Node);
        }

        return caughtUp;
    }

    private async ValueTask<bool> CatchUpRowAsync(PeerDescriptor peer, string databaseKey, ChangeIndexRow? row, CancellationToken cancellationToken)
    {
        if (row is not null && InSyncWith(_index.Get(databaseKey), peer.Node, row))
        {
            return true;
        }

        if (!_engine.DatabaseExists(databaseKey)
            && _index.Peek(databaseKey).Cold
            && !await HydrateForCatchUpAsync(peer, databaseKey, cancellationToken))
        {
            return false;
        }

        return row is not null
            ? await SyncDatabaseFromPeerAsync(peer, ToSummary(row), cancellationToken)
            : (await PullDatabaseAsync(peer, databaseKey, highWaterHint: -1, cancellationToken)).CaughtUp;
    }

    public int StalledCatchUps => _failing.Values.Count(static failing => failing.Stalled);

    private readonly record struct FailingCatchUp(long FirstFailure, long NextRetry, bool Stalled = false);

    [LoggerMessage(EventId = 7189, Level = LogLevel.Error, Message = "{DatabaseKey} has not caught up for more than {Seconds} s although {Behind} peer(s) hold newer data and answer; this server keeps answering with old data for it")]
    private static partial void LogCatchUpStalled(ILogger logger, string databaseKey, long seconds, int behind);

    [LoggerMessage(EventId = 7118, Level = LogLevel.Warning, Message = "Replication could not catch up {DatabaseKey} from {Behind} peer(s); retrying in the background, reads wait at most the catch-up bound")]
    private static partial void LogCatchUpFailing(ILogger logger, string databaseKey, int behind);

    [LoggerMessage(EventId = 7129, Level = LogLevel.Error, Message = "Replication background catch-up of {DatabaseKey} failed unexpectedly; it is retried on the next catch-up tick")]
    private static partial void LogCatchUpCrashed(ILogger logger, string databaseKey, Exception exception);
}
