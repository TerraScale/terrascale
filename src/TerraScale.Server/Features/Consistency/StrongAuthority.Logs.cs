using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace TerraScale.Server.Features.Consistency;

public sealed partial class StrongAuthority
{
    private const int LogsPerAnnouncement = 500;
    private static readonly TimeSpan AnnounceEvery = TimeSpan.FromSeconds(10);

    private const int LogsAtOnce = 4;
    private const string BootIdPath = "/proc/sys/kernel/random/boot_id";
    private static readonly TimeSpan ListEvery = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<string, bool> _following = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _readingLogs = new(LogsAtOnce, LogsAtOnce);
    private long _listedAt;
    private long _announcedAt;
    private int _announcing;

    private async Task AnnounceLogsAsync(CancellationToken cancellationToken)
    {
        try
        {
            await NoteEveryDatabaseAsync(cancellationToken).ConfigureAwait(false);
            var logs = new List<StrongLogLife>();
            foreach (var (engineKey, mode) in _modes)
            {
                if (mode.IsStrong && _engine.DatabaseExists(engineKey) && await _engine.ReadLogLifeAsync(engineKey, cancellationToken: cancellationToken).ConfigureAwait(false) is long life)
                {
                    logs.Add(new StrongLogLife(engineKey, life));
                }
            }

            foreach (var part in logs.Chunk(LogsPerAnnouncement))
            {
                await Task.WhenAll(_discovery.GetPeers().Select(peer => _peers.PostAsync(
                    peer, "logs", new StrongLogLivesRequest(_config.Node, part), StrongPeerClient.JoinTimeout, cancellationToken).AsTask())).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            LogTickFailed(_logger, "logs", ex);
        }
        finally
        {
            Volatile.Write(ref _announcing, 0);
        }
    }

    private async ValueTask NoteEveryDatabaseAsync(CancellationToken cancellationToken)
    {
        if (_listedAt != 0 && _time.GetElapsedTime(_listedAt) < ListEvery)
        {
            return;
        }

        var isCurrent = _replication.IsQueueNodeReady;
        var after = string.Empty;
        while (true)
        {
            if (await _systemStore.ListConsistentDatabasesAsync(after, cancellationToken).ConfigureAwait(false) is not IReadOnlyList<DatabaseInfo> page)
            {
                return;
            }

            if (page.Count == 0)
            {
                _listedAt = isCurrent ? _time.GetTimestamp() : 0;
                return;
            }

            foreach (var database in page)
            {
                Note(database);
            }

            after = page[^1].Id;
        }
    }

    internal StrongPeerAnswer AcceptLogs(StrongLogLivesRequest request)
    {
        StrongLogLife[] unknown = [.. request.Logs.Where(log => !_engine.ReadsLogLife(log.EngineKey, request.Node, log.Life) && _engine.DatabaseExists(log.EngineKey))];
        if (unknown.Length > 0 && _following.TryAdd($"{request.Node}\n{request.Logs[0].EngineKey}", true))
        {
            _ = Task.Run(() => FollowLogsAsync(request.Node, $"{request.Node}\n{request.Logs[0].EngineKey}", unknown, _stop.Token), CancellationToken.None);
        }

        return new StrongPeerAnswer(true);
    }

    private async Task FollowLogsAsync(string node, string run, StrongLogLife[] logs, CancellationToken cancellationToken)
    {
        try
        {
            await Parallel.ForEachAsync(logs, new ParallelOptions { MaxDegreeOfParallelism = LogsAtOnce, CancellationToken = cancellationToken }, async (log, token) =>
            {
                if (await _engine.KeepsOwnerOrderAsync(log.EngineKey, token).ConfigureAwait(false))
                {
                    await FollowLogAsync(node, log.EngineKey, log.Life, token).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            LogTickFailed(_logger, "logs", ex);
        }
        finally
        {
            _following.TryRemove(run, out _);
        }
    }

    private long ReadPowerLosses(bool clean)
    {
        var path = Path.Combine(_directory, "power");
        var boot = File.Exists(BootIdPath) ? File.ReadAllText(BootIdPath).Trim() : string.Empty;
        var saved = File.Exists(path) ? File.ReadAllText(path).Split(' ') : [];
        var known = saved.Length == 2 && long.TryParse(saved[1], NumberStyles.None, CultureInfo.InvariantCulture, out var last) ? last : 0;
        var lost = !clean && (boot.Length == 0 || saved.Length != 2 || !string.Equals(saved[0], boot, StringComparison.Ordinal));
        var losses = lost || known == 0 ? Random.Shared.NextInt64(1, long.MaxValue) : known;
        var temporary = path + ".new";
        using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write))
        {
            file.Write(Encoding.UTF8.GetBytes($"{(boot.Length == 0 ? "-" : boot)} {losses.ToString(CultureInfo.InvariantCulture)}"));
            file.Flush(flushToDisk: true);
        }

        File.Move(temporary, path, overwrite: true);
        return losses;
    }

    private async ValueTask<bool> FollowLogAsync(string node, string engineKey, long life, CancellationToken cancellationToken)
    {
        if (await _replication.TrackLogLifeAsync(node, engineKey, life, cancellationToken).ConfigureAwait(false) is not { } changed)
        {
            return false;
        }

        if (changed)
        {
            LogReadsAgain(_logger, engineKey, node);
            _ = Task.Run(() => ReadLogQuietlyAsync(node, engineKey, _stop.Token), CancellationToken.None);
        }

        return true;
    }

    private async Task ReadLogQuietlyAsync(string node, string engineKey, CancellationToken cancellationToken)
    {
        try
        {
            await _readingLogs.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await _replication.ReadLogAsync(node, engineKey, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _readingLogs.Release();
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            LogTickFailed(_logger, engineKey, ex);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Reading the changes of {Database} from {Node} from the start, because that server has a new copy")]
    private static partial void LogReadsAgain(ILogger logger, string database, string node);
}
