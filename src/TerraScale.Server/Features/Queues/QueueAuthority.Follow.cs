using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using NATS.Client.Core;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Queues;

public sealed partial class QueueAuthority
{
    private const int FollowMinCalls = 30;
    private const double FollowShare = 0.75;
    private const int FollowMovesPerPass = 4;
    private const int FollowPatience = 10;
    private const int FollowSyncTries = 12;
    private static readonly TimeSpan FollowSyncPause = TimeSpan.FromMilliseconds(250);

    private readonly TimeSpan _followWindow = ReadFollowWindow();
    private readonly ConcurrentDictionary<string, QueueUsage> _usage = new(StringComparer.Ordinal);
    private Task? _followTask;

    internal event Action<string>? OwnerLost;

    internal void NoteUse(HttpContext context, string dbKey)
    {
        if (_nats is null || _followWindow == TimeSpan.Zero || !HttpMethods.IsPost(context.Request.Method)) { return; }
        if (ForwardingNode(context.Request) is not { } node)
        {
            if (_usage.TryGetValue(dbKey, out var known)) { known.CountHere(); }
            return;
        }
        _usage.GetOrAdd(dbKey, static (_, now) => new QueueUsage(now), _time.GetTimestamp()).CountFrom(node);
    }

    private string? ForwardingNode(HttpRequest request)
    {
        var node = request.Headers[PeerAuth.NodeHeaderName].ToString();
        if (node.Length == 0) { return null; }
        var secret = SHA256.HashData(Encoding.UTF8.GetBytes(request.Headers[PeerAuth.HeaderName].ToString()));
        return CryptographicOperations.FixedTimeEquals(secret, _replicationConfig.PeerSecretHash) && _discovery.Find(node) is not null ? node : null;
    }

    private async Task RunFollowLoopAsync(CancellationToken ct)
    {
        var pause = TimeSpan.FromTicks(Math.Max(TimeSpan.TicksPerSecond / 4, _followWindow.Ticks / 12));
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(pause, _time, ct).ConfigureAwait(false);
                await FollowUsageAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is NatsException or TimeoutException or IOException or OperationCanceledException or InvalidOperationException)
            {
                LogUnavailable(_logger, ex.GetType().Name);
            }
        }
    }

    private async Task FollowUsageAsync(CancellationToken ct)
    {
        var moves = 0;
        foreach (var (dbKey, usage) in _usage)
        {
            if (moves >= FollowMovesPerPass || Volatile.Read(ref _stopping) != 0) { return; }
            if (!IsDbOwnedWithActiveLease(dbKey, out _, out _, requireNotDraining: true) || !_dbOwners.TryGetValue(dbKey, out var owned))
            {
                _usage.TryRemove(new KeyValuePair<string, QueueUsage>(dbKey, usage));
                continue;
            }
            var age = _time.GetElapsedTime(usage.StartedAt);
            if (age < _followWindow * usage.Windows) { continue; }
            var (here, elsewhere) = usage.Read();
            var total = here + elsewhere.Sum(static pair => pair.Value);
            if (total < FollowMinCalls && age < _followWindow * FollowPatience) { continue; }
            var target = total < FollowMinCalls ? null : FollowTarget(elsewhere, total);
            if (target is null)
            {
                _usage.TryRemove(new KeyValuePair<string, QueueUsage>(dbKey, usage));
                continue;
            }
            moves++;
            if (await FollowAsync(owned.Payload, target, ct).ConfigureAwait(false))
            {
                _usage.TryRemove(new KeyValuePair<string, QueueUsage>(dbKey, usage));
            }
            else
            {
                _usage[dbKey] = new QueueUsage(_time.GetTimestamp()) { Windows = FollowPatience };
            }
        }
    }

    private string? FollowTarget(List<KeyValuePair<string, long>> elsewhere, long total)
    {
        var best = elsewhere
            .Select(pair => (Node: pair.Key, Region: ResolveNodeRegion(pair.Key), Calls: pair.Value))
            .Where(use => use.Region is not null && !string.Equals(use.Region, _config.Region, StringComparison.OrdinalIgnoreCase))
            .GroupBy(static use => use.Region!, StringComparer.OrdinalIgnoreCase)
            .MaxBy(static region => region.Sum(static use => use.Calls));
        return best is not null && best.Sum(static use => use.Calls) >= total * FollowShare
            ? best.Where(use => IsNodeLeaseLive(use.Node)).OrderByDescending(static use => use.Calls).Select(static use => use.Node).FirstOrDefault()
            : null;
    }

    private async Task<bool> FollowAsync(QueueOwnerPayload owned, string target, CancellationToken ct)
    {
        if (owned.ProjectId is not { Length: > 0 } project || owned.DatabaseName is not { Length: > 0 } name
            || await _systemStore.GetDatabaseByNameAsync(project, name, ct).ConfigureAwait(false) is not DatabaseInfo database
            || !string.Equals(database.Id, owned.DatabaseId, StringComparison.Ordinal)
            || ResolveNodeRegion(target) is not { } region || !DatabaseRegions.AllowsRegion(database.Regions, region))
        {
            return true;
        }
        var engineKey = SystemStore.ResolveEngineKey(project, name);
        if (!await HasNearlyEverythingAsync(target, database, engineKey, ct).ConfigureAwait(false))
        {
            LogFollowPostponed(_logger, engineKey, target, "behind", null);
            return false;
        }
        var moved = await MoveDatabaseAsync(database, target, dryRun: false, expectedOwner: _config.Node, ct).ConfigureAwait(false);
        if (!string.Equals(moved.Status, "moved", StringComparison.Ordinal))
        {
            LogFollowPostponed(_logger, engineKey, target, moved.Status, moved.Detail);
            return false;
        }
        LogOwnershipMoved(_logger, engineKey, moved.ToNode, moved.Term, "usage");
        return true;
    }

    private async Task<bool> HasNearlyEverythingAsync(string target, DatabaseInfo database, string engineKey, CancellationToken ct)
    {
        if (await _replication.GetLocalQueueWatermarkAsync(engineKey, ct).ConfigureAwait(false) is not { } mark) { return false; }
        for (var i = 0; i < FollowSyncTries; i++)
        {
            await Task.Delay(FollowSyncPause, _time, ct).ConfigureAwait(false);
            if (await DoesNodeHaveSeqAsync(target, database, engineKey, _config.Node, mark.LastSeq, mark.RestoreEpoch, ct).ConfigureAwait(false)) { return true; }
        }
        return false;
    }

    private void AnnounceLost(CachedOwner? before, CachedOwner after)
    {
        if (before is null || !IsMineAndServing(before) || IsMineAndServing(after)) { return; }
        if (after.Payload.ProjectId is { Length: > 0 } project && after.Payload.DatabaseName is { Length: > 0 } name)
        {
            OwnerLost?.Invoke(SystemStore.ResolveEngineKey(project, name));
        }
    }

    private bool IsMineAndServing(CachedOwner entry) =>
        QueueOwnerEncoding.IsServing(entry.Payload) && string.Equals(entry.Payload.Owner, _config.Node, StringComparison.Ordinal);

    private static TimeSpan ReadFollowWindow() =>
        int.TryParse(Environment.GetEnvironmentVariable("TS_QUEUE_FOLLOW_SECONDS"), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            ? TimeSpan.FromSeconds(seconds)
            : TimeSpan.FromMinutes(3);

    [LoggerMessage(7415, LogLevel.Information, "Queues of {DatabaseKey} stay here for now, although {Target} uses them ({Status} {Detail})")]
    private static partial void LogFollowPostponed(ILogger logger, string databaseKey, string target, string status, string? detail);

    private sealed class QueueUsage(long startedAt)
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<string, long> _elsewhere = new(StringComparer.Ordinal);
        private long _here;

        public long StartedAt { get; } = startedAt;

        public int Windows { get; init; } = 1;

        public void CountHere() => Interlocked.Increment(ref _here);

        public void CountFrom(string node)
        {
            lock (_gate) { _elsewhere[node] = _elsewhere.GetValueOrDefault(node) + 1; }
        }

        public (long Here, List<KeyValuePair<string, long>> Elsewhere) Read()
        {
            lock (_gate) { return (Interlocked.Read(ref _here), [.. _elsewhere]); }
        }
    }
}
