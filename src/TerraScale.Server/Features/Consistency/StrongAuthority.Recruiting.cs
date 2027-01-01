using System.Collections.Concurrent;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Consistency;

public sealed partial class StrongAuthority
{
    private const int RecruitsAtOnce = 8;
    private static readonly TimeSpan CopiesWait = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan CopyAnswerWait = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan NoCopyLimit = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan NoCopyLogEvery = TimeSpan.FromMinutes(10);

    private readonly SemaphoreSlim _recruits = new(RecruitsAtOnce, RecruitsAtOnce);
    private readonly long _startedAt;
    private readonly ConcurrentDictionary<string, Lazy<Task<StrongPeerAnswer>>> _copies = new(StringComparer.Ordinal);
    private int _hasCopies;

    internal bool HasCopies => Alone || Volatile.Read(ref _hasCopies) == 1;

    private async ValueTask RecruitInOrderAsync(StrongDatabase state, Func<PeerDescriptor, bool> accepts, CancellationToken cancellationToken)
    {
        await _recruits.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await RecruitAsync(state, accepts, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _recruits.Release();
        }
    }

    private async ValueTask<StrongPeerAnswer?> CopyApartAsync(string run, Func<CancellationToken, Task<StrongPeerAnswer>> copy)
    {
        var started = new Lazy<Task<StrongPeerAnswer>>(() => Task.Run(() => copy(_stop.Token), _stop.Token));
        var current = _copies.GetOrAdd(run, started);
        var running = current.Value;
        if (await Task.WhenAny(running, Task.Delay(CopyAnswerWait, _time, _stop.Token)).ConfigureAwait(false) != running)
        {
            return null;
        }

        _copies.TryRemove(new KeyValuePair<string, Lazy<Task<StrongPeerAnswer>>>(run, current));
        return await running.ConfigureAwait(false);
    }

    private async ValueTask<bool> ReadsAllOfAsync(StrongDatabase state, PeerDescriptor peer) =>
        await CopyApartAsync(
            $"read\n{peer.Node}\n{state.EngineKey}",
            async token => new StrongPeerAnswer(await _replication.PullQueueGapsFromPeerAsync(peer.Node, state.EngineKey, token).ConfigureAwait(false))).ConfigureAwait(false) is not null;

    private void WatchCopy(StrongDatabase state)
    {
        if (state.HasBackup || DatabaseRegionProxyMiddleware.SelectTargetPeers(_discovery, state.Regions ?? []).Count == 0)
        {
            if (state.NoCopyLoggedAt != 0)
            {
                LogCopyBack(_logger, state.EngineKey, state.Mode, (long)_time.GetElapsedTime(state.NoCopySince).TotalSeconds);
            }

            state.NoCopySince = 0;
            state.NoCopyLoggedAt = 0;
            state.NoCopyReason = string.Empty;
            return;
        }

        if (state.NoCopySince == 0)
        {
            state.NoCopySince = _time.GetTimestamp();
        }
        else if (_time.GetElapsedTime(state.NoCopySince) >= NoCopyLimit && (state.NoCopyLoggedAt == 0 || _time.GetElapsedTime(state.NoCopyLoggedAt) >= NoCopyLogEvery))
        {
            state.NoCopyLoggedAt = _time.GetTimestamp();
            LogNoCopy(_logger, state.EngineKey, state.Mode, (long)_time.GetElapsedTime(state.NoCopySince).TotalSeconds, state.NoCopyReason.Length > 0 ? state.NoCopyReason : "no other server accepts one");
        }
    }

    internal int CountWaitingFor(string node) => _discovery.Find(node) is { } peer
        ? _databases.Values.Count(state => state.Serving && state.Entry is { Backup: null } && DatabaseRegions.AllowsRegion(state.Regions ?? [], peer.Region))
        : 0;

    private async ValueTask CheckCopiesAsync(CancellationToken cancellationToken)
    {
        if (HasCopies)
        {
            return;
        }

        if (_time.GetElapsedTime(_startedAt) < CopiesWait)
        {
            if (!AcceptsRoles)
            {
                return;
            }

            var answers = await Task.WhenAll(_discovery.GetPeers().Select(peer => _peers.PingAsync(peer, cancellationToken).AsTask())).ConfigureAwait(false);
            if (Array.Exists(answers, static answer => answer is { Waiting: > 0 }))
            {
                return;
            }
        }

        Volatile.Write(ref _hasCopies, 1);
    }

    [LoggerMessage(7606, LogLevel.Error, "Database {DatabaseKey} ({Mode}) has had no second copy for {Seconds} s: {Reason}. Writes go on with one copy")]
    private static partial void LogNoCopy(ILogger logger, string databaseKey, string mode, long seconds, string reason);

    [LoggerMessage(7610, LogLevel.Information, "Database {DatabaseKey} ({Mode}) has a second copy again after {Seconds} s")]
    private static partial void LogCopyBack(ILogger logger, string databaseKey, string mode, long seconds);
}
