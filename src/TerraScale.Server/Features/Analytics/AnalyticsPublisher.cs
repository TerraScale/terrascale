using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Analytics;

public sealed partial class AnalyticsPublisher(
    AnalyticsStore store,
    AnalyticsRollupStore rollups,
    AnalyticsConfig config,
    PeerDiscovery discovery,
    AnalyticsPeerClient peers,
    TimeProvider timeProvider,
    ILogger<AnalyticsPublisher> logger)
{
    private const int BatchRollups = 500;

    private static readonly TimeSpan ExpiryInterval = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan UnreachableGrace = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan PausedReminder = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan PausedWarnAfter = TimeSpan.FromMinutes(5);

    private readonly Dictionary<string, bool> _answeredCurrent = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Since> _unreachableSince = new(StringComparer.Ordinal);

    private bool _seeded;
    private bool _collections;
    private bool _pauseWarningLogged;
    private Since? _pausedSince;
    private Since? _warnedAt;
    private string? _pausedFor;
    private DateTimeOffset _lastExpiry = DateTimeOffset.MinValue;

    public async ValueTask PublishAsync(CancellationToken cancellationToken)
    {
        var watermarks = await rollups.ReadWatermarksAsync(cancellationToken);
        await (watermarks switch
        {
            IReadOnlyDictionary<string, NodeWatermark> marks => PublishAsync(marks, cancellationToken),
            AnalyticsStorageFailure failure => Skip(failure),
        });
    }

    private async ValueTask PublishAsync(IReadOnlyDictionary<string, NodeWatermark> marks, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var own = marks.TryGetValue(config.Node, out var mark) ? mark : null;
        if (!_seeded && !await SeedAsync(own, now, cancellationToken))
        {
            return;
        }

        var closedBefore = AnalyticsWindow.Floor((now - config.PublishGrace).ToUnixTimeSeconds(), AnalyticsStore.HourStep);
        var backlog = await store.ReadPublishBacklogAsync(closedBefore, BatchRollups, cancellationToken);
        await (backlog switch
        {
            PublishBacklog found => PublishBacklogAsync(found.Rollups, own, marks, now, closedBefore, cancellationToken),
            AnalyticsStorageFailure failure => Skip(failure),
        });
    }

    private async ValueTask PublishBacklogAsync(
        IReadOnlyList<ClosedRollup> pending,
        NodeWatermark? own,
        IReadOnlyDictionary<string, NodeWatermark> marks,
        DateTimeOffset now,
        long closedBefore,
        CancellationToken cancellationToken)
    {
        if (await TargetAsync(closedBefore, cancellationToken) is not { } wanted)
        {
            return;
        }

        var expiryDue = now - _lastExpiry >= ExpiryInterval;
        var markMoves = own is null || own.PublishedThrough != wanted.Hours || own.DaysPublishedThrough != wanted.Days;
        if ((pending.Count == 0 && !markMoves && !expiryDue) || !await PeersReadyAsync(cancellationToken) || !await CollectionsAsync(cancellationToken))
        {
            return;
        }

        if (pending.Count > 0 && !await PublishRollupsAsync(pending, cancellationToken))
        {
            return;
        }

        if (await WriteMarksAsync(own, closedBefore, cancellationToken) && expiryDue)
        {
            _lastExpiry = now;
            await ExpireAsync(now, marks, cancellationToken);
        }
    }

    private async ValueTask<bool> SeedAsync(NodeWatermark? own, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!rollups.StopCleared && await rollups.ClearStopAsync(cancellationToken) is { } clearFailure)
        {
            return Fail(clearFailure);
        }

        var hourHorizon = AnalyticsWindow.Floor((now - AnalyticsConfig.ClusterHourRetention).ToUnixTimeSeconds(), AnalyticsStore.HourStep);
        var dayHorizon = AnalyticsWindow.Floor((now - AnalyticsConfig.ClusterDayRetention).ToUnixTimeSeconds(), AnalyticsStore.DayStep);
        var hoursFrom = Math.Max(hourHorizon, own?.PublishedThrough ?? hourHorizon);
        var daysFrom = Math.Max(dayHorizon, AnalyticsWindow.Floor(own?.DaysPublishedThrough ?? dayHorizon, AnalyticsStore.DayStep));
        var marked = await store.MarkUnpublishedAsync(hoursFrom, daysFrom, cancellationToken);
        _seeded = marked switch
        {
            AnalyticsFlushed seeded => Seeded(seeded.Buckets, hoursFrom, daysFrom),
            AnalyticsStorageFailure failure => Fail(failure),
        };
        return _seeded;
    }

    private bool Seeded(int rows, long hoursFrom, long daysFrom)
    {
        if (rows > 0)
        {
            LogSeeded(logger, rows, hoursFrom, daysFrom);
        }

        return true;
    }

    private async ValueTask<(long Hours, long Days)?> TargetAsync(long closedBefore, CancellationToken cancellationToken)
    {
        var closedDays = AnalyticsWindow.Floor(closedBefore, AnalyticsStore.DayStep);
        var oldest = await store.OldestDirtyAsync(closedBefore, cancellationToken);
        return oldest switch
        {
            OldestDirty found => (Math.Min(closedBefore, found.Hour ?? closedBefore), Math.Min(closedDays, found.Day ?? closedDays)),
            AnalyticsStorageFailure failure => Unknown(failure),
        };
    }

    private async ValueTask<bool> PeersReadyAsync(CancellationToken cancellationToken)
    {
        var listed = discovery.GetPeers();
        var probes = await Task.WhenAll(listed.Select(peer => peers.ProbeAsync(peer, cancellationToken).AsTask()));
        var now = Now();
        var blocking = new List<(string Node, string Reason)>();
        foreach (var probe in probes)
        {
            var blocked = probe switch
            {
                AnalyticsPeerReady ready => Answered(ready.PeerNode, true, null),
                PeerRejected rejected => Answered(rejected.PeerNode, false, rejected.Reason),
                PeerUnreachable unreachable => Unanswered(unreachable, now),
            };
            if (blocked is { } reason)
            {
                blocking.Add(reason);
            }
        }

        if (blocking.Count == 0)
        {
            if (_pausedSince is { } since)
            {
                var pausedMinutes = Minutes(since);
                LogResumed(logger, pausedMinutes);
            }

            _pausedSince = null;
            _warnedAt = null;
            _pausedFor = null;
            _pauseWarningLogged = false;
            return true;
        }

        var names = string.Join(", ", blocking.Select(static block => block.Node));
        _pausedSince ??= now;
        var pausedFor = Elapsed(_pausedSince.Value);
        var changed = !string.Equals(names, _pausedFor, StringComparison.Ordinal) || _warnedAt is null;
        var escalated = !_pauseWarningLogged && pausedFor >= PausedWarnAfter;
        var reminder = _pauseWarningLogged && _warnedAt is { } warned && Elapsed(warned) >= PausedReminder;
        if (changed || escalated || reminder)
        {
            var minutes = Minutes(_pausedSince.Value);
            var reasons = string.Join("; ", blocking.Select(static block => $"{block.Node}: {block.Reason}"));
            if (pausedFor >= PausedWarnAfter)
            {
                LogPausedWarning(logger, minutes, reasons);
                _pauseWarningLogged = true;
            }
            else
            {
                LogPausedInfo(logger, minutes, reasons);
                _pauseWarningLogged = false;
            }

            _pausedFor = names;
            _warnedAt = now;
        }

        return false;
    }

    private (string Node, string Reason)? Answered(string node, bool current, string? rejected)
    {
        _answeredCurrent[node] = current;
        _unreachableSince.Remove(node);
        return rejected is null ? null : (node, rejected);
    }

    private (string Node, string Reason)? Unanswered(PeerUnreachable unreachable, Since now)
    {
        var node = unreachable.PeerNode;
        if (_answeredCurrent.TryGetValue(node, out var current) && current)
        {
            return null;
        }

        if (!_unreachableSince.TryGetValue(node, out var since))
        {
            since = now;
            _unreachableSince[node] = since;
        }

        return Elapsed(since) < UnreachableGrace
            ? (node, $"unreachable and not yet seen on a current build; publication continues without it {UnreachableGrace.TotalMinutes:0} min after the first failed probe ({unreachable.Reason})")
            : null;
    }

    private Since Now() => new(timeProvider.GetUtcNow(), timeProvider.GetTimestamp());

    private TimeSpan Elapsed(Since since)
    {
        var wall = timeProvider.GetUtcNow() - since.Wall;
        var monotonic = timeProvider.GetElapsedTime(since.Timestamp);
        return wall > monotonic ? wall : monotonic;
    }

    private long Minutes(Since since) => (long)Elapsed(since).TotalMinutes;

    private async ValueTask<bool> CollectionsAsync(CancellationToken cancellationToken)
    {
        if (!_collections)
        {
            _collections = await rollups.EnsureCollectionsAsync(cancellationToken) is not { } failure || Fail(failure);
        }

        return _collections;
    }

    private async ValueTask<bool> PublishRollupsAsync(IReadOnlyList<ClosedRollup> pending, CancellationToken cancellationToken)
    {
        var outcome = await rollups.PublishAsync(pending, cancellationToken);
        return outcome switch
        {
            RollupsPublished published => await SettleAsync(published, pending.Count, cancellationToken),
            AnalyticsStorageFailure failure => Fail(failure),
        };
    }

    private async ValueTask<bool> SettleAsync(RollupsPublished published, int requested, CancellationToken cancellationToken)
    {
        if (published.ProjectsGone > 0)
        {
            LogProjectsGone(logger, published.ProjectsGone);
        }

        var completed = await store.CompletePublishedAsync(published.Settled, cancellationToken);
        return completed switch
        {
            AnalyticsFlushed => published.Settled.Count == requested,
            AnalyticsStorageFailure failure => Fail(failure),
        };
    }

    private async ValueTask<bool> WriteMarksAsync(NodeWatermark? own, long closedBefore, CancellationToken cancellationToken)
    {
        if (await TargetAsync(closedBefore, cancellationToken) is not { } target)
        {
            return false;
        }

        if (own is not null && own.PublishedThrough == target.Hours && own.DaysPublishedThrough == target.Days)
        {
            return true;
        }

        return await rollups.WriteWatermarkAsync(target.Hours, target.Days, cancellationToken) is not { } failure || Fail(failure);
    }

    private async ValueTask ExpireAsync(DateTimeOffset now, IReadOnlyDictionary<string, NodeWatermark> marks, CancellationToken cancellationToken)
    {
        var cutoff = (now - AnalyticsConfig.ClusterDayRetention).ToUnixTimeSeconds();
        if (!await ExpireNodeAsync(config.Node, (now - AnalyticsConfig.ClusterHourRetention).ToUnixTimeSeconds(), cutoff, cancellationToken))
        {
            return;
        }

        foreach (var (node, mark) in marks)
        {
            if (string.Equals(node, config.Node, StringComparison.Ordinal) || discovery.Find(node) is not null || mark.PublishedThrough >= cutoff)
            {
                continue;
            }

            if (!await ExpireNodeAsync(node, cutoff, cutoff, cancellationToken)
                || (await rollups.ForgetNodeAsync(node, cancellationToken) is { } forgetFailure && !Fail(forgetFailure)))
            {
                return;
            }
        }
    }

    private async ValueTask<bool> ExpireNodeAsync(string node, long hourCutoff, long dayCutoff, CancellationToken cancellationToken)
    {
        var hours = await rollups.ExpireAsync(node, AnalyticsStore.HourStep, hourCutoff, cancellationToken);
        var days = hours switch
        {
            int => await rollups.ExpireAsync(node, AnalyticsStore.DayStep, dayCutoff, cancellationToken),
            AnalyticsStorageFailure failure => failure,
        };
        return days switch
        {
            int => true,
            AnalyticsStorageFailure failure => Fail(failure),
        };
    }

    private bool Fail(AnalyticsStorageFailure failure)
    {
        LogPublishFailed(logger, failure.Message);
        return false;
    }

    private ValueTask Skip(AnalyticsStorageFailure failure)
    {
        Fail(failure);
        return ValueTask.CompletedTask;
    }

    private (long Hours, long Days)? Unknown(AnalyticsStorageFailure failure)
    {
        Fail(failure);
        return null;
    }

    [LoggerMessage(EventId = 7640, Level = LogLevel.Warning, Message = "Analytics rollup publication failed and will be retried: {Reason}")]
    private static partial void LogPublishFailed(ILogger logger, string reason);

    [LoggerMessage(EventId = 7641, Level = LogLevel.Information, Message = "Analytics rollup publication skipped {Count} hours of deleted projects")]
    private static partial void LogProjectsGone(ILogger logger, int count);

    [LoggerMessage(EventId = 7642, Level = LogLevel.Information, Message = "Analytics rollup publication is paused for {Minutes} min; waiting for: {Peers}")]
    private static partial void LogPausedInfo(ILogger logger, long minutes, string peers);

    [LoggerMessage(EventId = 7649, Level = LogLevel.Warning, Message = "Analytics rollup publication has been paused for {Minutes} min; waiting for: {Peers}")]
    private static partial void LogPausedWarning(ILogger logger, long minutes, string peers);

    [LoggerMessage(EventId = 7643, Level = LogLevel.Information, Message = "Analytics rollup publication resumed after {Minutes} min")]
    private static partial void LogResumed(ILogger logger, long minutes);

    [LoggerMessage(EventId = 7644, Level = LogLevel.Information, Message = "Analytics marked {Rows} local rollups unpublished at start (hours from epoch {HoursFrom}, days from epoch {DaysFrom})")]
    private static partial void LogSeeded(ILogger logger, int rows, long hoursFrom, long daysFrom);

    private readonly record struct Since(DateTimeOffset Wall, long Timestamp);
}
