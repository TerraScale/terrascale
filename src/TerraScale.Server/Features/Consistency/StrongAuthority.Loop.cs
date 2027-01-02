using System.Collections.Concurrent;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Consistency;

public sealed partial class StrongAuthority
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ReplaceBackupAfter = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan GiveUpAfter = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan OwnerSilentFor = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan RebalanceEvery = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ExistenceCheckEvery = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, NodeHealth> _nodes = new(StringComparer.Ordinal);

    private readonly record struct NodeHealth(bool Reachable, string Incarnation, long DownSince, bool Refuses = false);

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await ProbeNodesAsync(cancellationToken).ConfigureAwait(false);
                await CheckCopiesAsync(cancellationToken).ConfigureAwait(false);
                KickChanges();
                foreach (var state in _databases.Values)
                {
                    Kick(state);
                }

                if (_time.GetElapsedTime(Volatile.Read(ref _announcedAt)) >= AnnounceEvery && Interlocked.Exchange(ref _announcing, 1) == 0)
                {
                    Volatile.Write(ref _announcedAt, _time.GetTimestamp());
                    _ = Task.Run(() => AnnounceLogsAsync(_stop.Token), CancellationToken.None);
                }

                await Task.Delay(TickInterval, _time, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private void Kick(StrongDatabase state)
    {
        if (Interlocked.Exchange(ref state.Ticking, 1) == 0)
        {
            _ = Task.Run(() => TickQuietlyAsync(state, _stop.Token), CancellationToken.None);
        }
    }

    private async Task ProbeNodesAsync(CancellationToken cancellationToken)
    {
        var wanted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var state in _databases.Values)
        {
            if ((state.Entry ?? state.Log?.Entry) is { } entry && entry.Includes(_config.Node))
            {
                wanted.Add(entry.Owner);
                if (entry.Backup is { } backup)
                {
                    wanted.Add(backup);
                }
            }
        }

        wanted.Remove(_config.Node);
        await Task.WhenAll(wanted.Select(node => ProbeAsync(node, cancellationToken))).ConfigureAwait(false);
    }

    private async Task ProbeAsync(string node, CancellationToken cancellationToken)
    {
        StrongProbeOutcome answer = _discovery.Find(node) is { } peer ? await _peers.ProbeAsync(peer, cancellationToken).ConfigureAwait(false) : new StrongPingSilent();
        var now = _time.GetTimestamp();
        NodeHealth? previous = _nodes.TryGetValue(node, out var known) ? known : null;
        _nodes[node] = answer switch
        {
            StrongPing up => new NodeHealth(true, up.Incarnation, 0),
            StrongPingRefused => Down(previous, now, refuses: true),
            StrongPingSilent => Down(previous, now, refuses: false),
        };
    }

    private static NodeHealth Down(NodeHealth? previous, long now, bool refuses) =>
        previous is { Reachable: false } down && down.Refuses == refuses
            ? down
            : new NodeHealth(false, previous?.Incarnation ?? string.Empty, now, refuses);

    private bool IsAway(StrongDatabase state, string owner) =>
        _nodes.TryGetValue(owner, out var health)
        && !health.Reachable
        && _time.GetElapsedTime(health.DownSince) >= OwnerSilentFor
        && (!health.Refuses || Volatile.Read(ref state.OwnerFails));

    private void NoteOwnerAnswer(StrongDatabase state, bool served)
    {
        if (served)
        {
            Volatile.Write(ref state.OwnerFailsSince, 0);
            Volatile.Write(ref state.OwnerFails, false);
        }
        else if (Interlocked.CompareExchange(ref state.OwnerFailsSince, _time.GetTimestamp(), 0) is not 0 and var since && _time.GetElapsedTime(since) >= OwnerSilentFor)
        {
            Volatile.Write(ref state.OwnerFails, true);
        }
    }

    private async Task TickQuietlyAsync(StrongDatabase state, CancellationToken cancellationToken)
    {
        try
        {
            await TickAsync(state, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            LogTickFailed(_logger, state.EngineKey, ex);
        }
        finally
        {
            Volatile.Write(ref state.Ticking, 0);
        }
    }

    private async ValueTask TickAsync(StrongDatabase state, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _isStopping) == 1)
        {
            return;
        }

        if (state.Regions is null || _time.GetElapsedTime(state.LastExistenceCheckAt) >= ExistenceCheckEvery)
        {
            state.LastExistenceCheckAt = _time.GetTimestamp();
            if (!await CheckExistenceAsync(state, cancellationToken).ConfigureAwait(false))
            {
                return;
            }
        }

        if (state.Serving)
        {
            NoteOwnerAnswer(state, served: true);
            await TickOwnerAsync(state, cancellationToken).ConfigureAwait(false);
            return;
        }

        if ((state.Log?.Entry ?? state.Log?.Next) is null)
        {
            return;
        }

        if (state.Entry is null || state.Sealed)
        {
            var read = await RefreshAsync(state, cancellationToken).ConfigureAwait(false);
            if (read is not StrongEntryFound)
            {
                return;
            }

            if (state.Entry is { } seen && !IsMine(seen))
            {
                state.Sealed = false;
            }
        }

        if (state.Entry is not { } entry)
        {
            return;
        }

        if (string.Equals(entry.Owner, _config.Node, StringComparison.Ordinal))
        {
            if (await TakeOverAsync(state, release: null, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            if (state.Entry is { Backup: not null } mine && CannotResume(state, mine))
            {
                await HandOffAsync(state, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await GiveUpWhenStuckAsync(state, cancellationToken).ConfigureAwait(false);
            }
        }
        else if (entry.Includes(_config.Node) && IsAway(state, entry.Owner)
            && _time.GetElapsedTime(Volatile.Read(ref state.PromisedAt)) >= Promise)
        {
            await TakeOverAsync(state, release: null, cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask GiveUpWhenStuckAsync(StrongDatabase state, CancellationToken cancellationToken)
    {
        if (state.StuckSince == 0)
        {
            state.StuckSince = _time.GetTimestamp();
            return;
        }

        if (_time.GetElapsedTime(state.StuckSince) < GiveUpAfter || !IsMine(state.Entry) || state.Entry is not { Former: { } former } current || _discovery.Find(former) is not { } peer)
        {
            return;
        }

        state.StuckSince = _time.GetTimestamp();
        await _peers.PostAsync(peer, "take-over", new StrongTakeOverRequest(state.Key, current, state.Revision, state.Index, GivenUp: true), StrongPeerClient.TakeOverTimeout, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask TickOwnerAsync(StrongDatabase state, CancellationToken cancellationToken)
    {
        WatchCopy(state);
        if (state.HasBackup && (_replication.Retirement.Sealed || state.CannotStage))
        {
            await HandOffAsync(state, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (state.Entry?.Backup is not { } backup)
        {
            await RecruitInOrderAsync(state, static _ => true, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (_nodes.TryGetValue(backup, out var health) && !health.Reachable)
        {
            state.BackupSuspect = true;
        }

        if (state.BackupSuspect && !state.BackupLost)
        {
            if (await RenewAsync(state, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            if (state.BackupDownSince == 0)
            {
                state.BackupDownSince = _time.GetTimestamp();
            }
        }

        if (state.BackupLost)
        {
            await RecruitInOrderAsync(state, static _ => true, cancellationToken).ConfigureAwait(false);
        }
        else if (state.BackupSuspect && _time.GetElapsedTime(state.BackupDownSince) >= ReplaceBackupAfter)
        {
            await RecruitInOrderAsync(state, peer => !string.Equals(peer.Node, backup, StringComparison.Ordinal), cancellationToken).ConfigureAwait(false);
        }
        else if (!state.BackupSuspect && _time.GetElapsedTime(state.LastRebalanceAt) >= RebalanceEvery)
        {
            state.LastRebalanceAt = _time.GetTimestamp();
            if (_discovery.Find(backup) is { } current && !string.Equals(current.Region, _config.Region, StringComparison.OrdinalIgnoreCase))
            {
                await RecruitInOrderAsync(state, peer => string.Equals(peer.Region, _config.Region, StringComparison.OrdinalIgnoreCase), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async ValueTask<bool> CheckExistenceAsync(StrongDatabase state, CancellationToken cancellationToken)
    {
        var found = await _systemStore.GetDatabaseByNameAsync(state.ProjectId, state.Name, cancellationToken).ConfigureAwait(false);
        return found switch
        {
            DatabaseInfo database when IsOutdated(database) => RepairLater(database),
            DatabaseInfo database when state.Matches(database) => await KeepAsync(state, database, cancellationToken).ConfigureAwait(false),
            DatabaseInfo database => await ForgetAsync(state, ForgetReason(state, database), cancellationToken).ConfigureAwait(false),
            SystemNotFound => await ForgetAsync(state, "the database was deleted", cancellationToken).ConfigureAwait(false),
            SystemStorageError => state.Regions is not null,
        };
    }

    private async ValueTask<bool> KeepAsync(StrongDatabase state, DatabaseInfo database, CancellationToken cancellationToken)
    {
        state.Regions = state.Region is null ? database.Regions : [state.Region];
        state.DeliversQueues = IsHome(database, state.Region);
        Note(database);
        if (state.Serving && await RefreshAsync(state, cancellationToken).ConfigureAwait(false) is StrongEntryMissing)
        {
            await CreateOwnerAsync(state, cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    private static string ForgetReason(StrongDatabase state, DatabaseInfo database) =>
        !string.Equals(state.DatabaseId, database.Id, StringComparison.Ordinal) ? "the database was deleted"
        : !database.IsStrong ? "the database changed its consistency"
        : "the database consistency epoch changed";

    private async ValueTask<bool> ForgetAsync(StrongDatabase state, string reason, CancellationToken cancellationToken)
    {
        if (!_replication.IsQueueNodeReady)
        {
            return false;
        }

        StepDown(state, reason, expected: true);
        if (_owners is not null && (state.Log?.Entry ?? state.Entry)?.Includes(_config.Node) == true
            && !await _owners.RemoveAsync(state.Key, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        await state.LogTurn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            state.Log?.Delete();
            state.Log = null;
        }
        finally
        {
            state.LogTurn.Release();
        }

        _databases.TryRemove(state.Key, out _);
        _local.TryRemove(new KeyValuePair<string, StrongDatabase>(KeyOf(state.ProjectId, state.DatabaseId, null), state));
        _byEngineKey.TryRemove(new KeyValuePair<string, StrongDatabase>(state.EngineKey, state));

        return false;
    }
}
