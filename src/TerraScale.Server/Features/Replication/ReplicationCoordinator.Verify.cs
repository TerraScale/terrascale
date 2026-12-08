using System.Collections.Concurrent;
using TerraScale.Engine;

namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicationCoordinator
{
    public const string UnverifiedMarkerFileName = "unverified-copies.marker";
    public static readonly TimeSpan UnverifiedFirstWarning = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan UnverifiedWarningInterval = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<string, byte> _verifiedPeers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, UnverifiedWarning> _unverifiedWarnings = new(StringComparer.Ordinal);
    private readonly bool _uncleanStart;
    private string _unverifiedMarkerPath = string.Empty;
    private int _allVerified;

    private bool EnterUnverified(DocumentEngine engine)
    {
        _unverifiedMarkerPath = Path.Combine(_config.StateDirectory, UnverifiedMarkerFileName);
        var marked = File.Exists(_unverifiedMarkerPath);
        if (!(_index.NeedsRecovery || marked) || !HasTenantFiles(engine))
        {
            if (marked)
            {
                RemoveUnverifiedMarker();
            }

            return false;
        }

        if (marked)
        {
            LogUnverifiedResumed(_logger, _unverifiedMarkerPath);
            return true;
        }

        try
        {
            Directory.CreateDirectory(_config.StateDirectory);
            using var stream = new FileStream(_unverifiedMarkerPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
            stream.Write(System.Text.Encoding.UTF8.GetBytes(_timeProvider.GetUtcNow().ToString("O")));
            stream.Flush(flushToDisk: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _index.HoldFence();
            LogUnverifiedMarkerFailed(_logger, _unverifiedMarkerPath, ex.Message);
        }

        return true;
    }

    private void RemoveUnverifiedMarker()
    {
        try
        {
            File.Delete(_unverifiedMarkerPath);
            _index.ReleaseFence();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogUnverifiedMarkerFailed(_logger, _unverifiedMarkerPath, ex.Message);
        }
    }

    private void SettleVerified()
    {
        if (Interlocked.CompareExchange(ref _allVerified, 1, 0) == 0)
        {
            RemoveUnverifiedMarker();
            _unverifiedWarnings.Clear();
            LogEveryPeerVerified(_logger);
        }
    }

    private bool Unverified()
    {
        if (!_uncleanStart || Volatile.Read(ref _allVerified) == 1)
        {
            return false;
        }

        var peers = _discovery.GetPeers();
        for (var i = 0; i < peers.Count; i++)
        {
            if (!_verifiedPeers.ContainsKey(peers[i].Node))
            {
                return true;
            }
        }

        SettleVerified();
        return false;
    }

    private List<string> UnverifiedPeers()
    {
        var pending = new List<string>();
        if (!_uncleanStart || Volatile.Read(ref _allVerified) == 1)
        {
            return pending;
        }

        var peers = _discovery.GetPeers();
        for (var i = 0; i < peers.Count; i++)
        {
            if (!_verifiedPeers.ContainsKey(peers[i].Node))
            {
                pending.Add(peers[i].Node);
            }
        }

        if (pending.Count == 0)
        {
            SettleVerified();
        }

        return pending;
    }

    private void NoteVerified(string node)
    {
        if (_uncleanStart && _index.Ready && _verifiedPeers.TryAdd(node, 0))
        {
            LogPeerVerified(_logger, node);
            Unverified();
        }
    }

    private void WarnUnverified()
    {
        var pending = UnverifiedPeers();
        if (pending.Count == 0)
        {
            return;
        }

        var now = _timeProvider.GetTimestamp();
        var skipped = Interlocked.Read(ref _backupsSkipped);
        for (var i = 0; i < pending.Count; i++)
        {
            var node = pending[i];
            var warning = _unverifiedWarnings.GetOrAdd(node, static (_, state) => new UnverifiedWarning(state.Now, state.Skipped, UnverifiedFirstWarning), (Now: now, Skipped: skipped));
            if (_timeProvider.GetElapsedTime(warning.Since, now) < warning.Due)
            {
                continue;
            }

            _unverifiedWarnings[node] = new UnverifiedWarning(now, skipped, UnverifiedWarningInterval);
            LogUnverifiedPeerWarning(_logger, node, _index.CountHeldOrBehind(), skipped - warning.SkippedAt);
        }

        foreach (var known in _unverifiedWarnings.Keys)
        {
            if (!pending.Contains(known))
            {
                _unverifiedWarnings.TryRemove(known, out _);
            }
        }
    }

    private readonly record struct UnverifiedWarning(long Since, long SkippedAt, TimeSpan Due);

    [LoggerMessage(EventId = 7108, Level = LogLevel.Information, Message = "Replication verified every local copy against peer {Node} after an unclean shutdown")]
    private static partial void LogPeerVerified(ILogger logger, string node);

    [LoggerMessage(EventId = 7115, Level = LogLevel.Information, Message = "Replication verified every local copy against every listed peer; copies are no longer labelled behind after the unclean shutdown")]
    private static partial void LogEveryPeerVerified(ILogger logger);

    [LoggerMessage(EventId = 7124, Level = LogLevel.Warning, Message = "Replication could not write or remove the unverified-copies marker at {MarkerPath}: {Detail}; the change index fence is withheld so the next start stays unverified")]
    private static partial void LogUnverifiedMarkerFailed(ILogger logger, string markerPath, string detail);

    [LoggerMessage(EventId = 7125, Level = LogLevel.Information, Message = "Replication found the unverified-copies marker at {MarkerPath}; local copies stay labelled behind until every listed peer is verified again")]
    private static partial void LogUnverifiedResumed(ILogger logger, string markerPath);

    [LoggerMessage(EventId = 7126, Level = LogLevel.Warning, Message = "Replication has not verified local copies against peer {Node} since an unclean shutdown: {LabelledCopies} copies are labelled behind and {BackupsSkipped} scheduled backups were skipped since the last warning. Bring the peer back, or remove it from the peers file")]
    private static partial void LogUnverifiedPeerWarning(ILogger logger, string node, int labelledCopies, long backupsSkipped);
}
