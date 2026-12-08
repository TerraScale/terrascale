using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Analytics;

public sealed partial class AnalyticsPublisher(
    AnalyticsStore store,
    AnalyticsRollupStore rollups,
    AnalyticsConfig config,
    PeerDiscovery discovery,
    TimeProvider timeProvider,
    ILogger<AnalyticsPublisher> logger)
{
    private const int BatchHours = 500;

    private static readonly TimeSpan ExpiryInterval = TimeSpan.FromMinutes(10);

    private long _watermark = -1;
    private long _dayWatermark = -1;
    private DateTimeOffset _lastExpiry = DateTimeOffset.MinValue;

    public async ValueTask PublishAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var closedBefore = AnalyticsWindow.Floor((now - config.PublishGrace).ToUnixTimeSeconds(), AnalyticsStore.HourStep);
        var closedDays = AnalyticsWindow.Floor(closedBefore, AnalyticsStore.DayStep);
        var backlog = await store.ReadPublishBacklogAsync(closedBefore, BatchHours, cancellationToken);
        var hours = backlog switch
        {
            PublishBacklog found => found.Rollups,
            AnalyticsStorageFailure failure => Failed(failure),
        };
        if (hours.Count > 0 && !await PublishHoursAsync(hours, cancellationToken))
        {
            return;
        }

        var oldest = await store.OldestDirtyAsync(closedBefore, cancellationToken);
        var (watermark, dayWatermark) = oldest switch
        {
            OldestDirty found => (Math.Min(closedBefore, found.Hour ?? closedBefore), Math.Min(closedDays, found.Day ?? closedDays)),
            AnalyticsStorageFailure failure => (Unchanged(failure), -1L),
        };
        if (watermark >= 0 && (watermark != _watermark || dayWatermark != _dayWatermark))
        {
            if (await rollups.WriteWatermarkAsync(watermark, dayWatermark, cancellationToken) is { } watermarkFailure)
            {
                Failed(watermarkFailure);
            }
            else
            {
                _watermark = watermark;
                _dayWatermark = dayWatermark;
            }
        }

        if (now - _lastExpiry >= ExpiryInterval)
        {
            _lastExpiry = now;
            await ExpireAsync(now, cancellationToken);
        }
    }

    private async ValueTask<bool> PublishHoursAsync(IReadOnlyList<ClosedRollup> hours, CancellationToken cancellationToken)
    {
        var outcome = await rollups.PublishAsync(hours, cancellationToken);
        var settled = outcome switch
        {
            RollupsPublished published => published,
            AnalyticsStorageFailure failure => new RollupsPublished(Failed(failure), 0),
        };
        if (settled.Settled.Count == 0)
        {
            return false;
        }

        if (settled.ProjectsGone > 0)
        {
            LogProjectsGone(logger, settled.ProjectsGone);
        }

        var completed = await store.CompletePublishedAsync(settled.Settled, cancellationToken);
        if (completed is AnalyticsStorageFailure completeFailure)
        {
            Failed(completeFailure);
            return false;
        }

        return settled.Settled.Count == hours.Count;
    }

    private async ValueTask ExpireAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var cutoff = (now - AnalyticsConfig.ClusterDayRetention).ToUnixTimeSeconds();
        var hours = await rollups.ExpireAsync(config.Node, AnalyticsStore.HourStep, (now - AnalyticsConfig.ClusterHourRetention).ToUnixTimeSeconds(), cancellationToken);
        var days = hours switch
        {
            int => await rollups.ExpireAsync(config.Node, AnalyticsStore.DayStep, cutoff, cancellationToken),
            AnalyticsStorageFailure failed => failed,
        };
        if (days is AnalyticsStorageFailure ownFailure)
        {
            Failed(ownFailure);
            return;
        }

        if (await rollups.ReadWatermarksAsync(cancellationToken) is not IReadOnlyDictionary<string, NodeWatermark> watermarks)
        {
            return;
        }

        foreach (var (node, mark) in watermarks)
        {
            if (string.Equals(node, config.Node, StringComparison.Ordinal) || discovery.Find(node) is not null || mark.PublishedThrough >= cutoff)
            {
                continue;
            }

            var retiredHours = await rollups.ExpireAsync(node, AnalyticsStore.HourStep, cutoff, cancellationToken);
            var retired = retiredHours switch
            {
                int => await rollups.ExpireAsync(node, AnalyticsStore.DayStep, cutoff, cancellationToken),
                AnalyticsStorageFailure expired => expired,
            };
            var failure = retired switch
            {
                int => await rollups.ForgetNodeAsync(node, cancellationToken),
                AnalyticsStorageFailure expired => expired,
            };
            if (failure is { } forgetFailure)
            {
                Failed(forgetFailure);
                return;
            }
        }
    }

    private IReadOnlyList<ClosedRollup> Failed(AnalyticsStorageFailure failure)
    {
        LogPublishFailed(logger, failure.Message);
        return [];
    }

    private long Unchanged(AnalyticsStorageFailure failure)
    {
        Failed(failure);
        return -1;
    }

    [LoggerMessage(EventId = 7640, Level = LogLevel.Warning, Message = "Analytics rollup publication failed and will be retried: {Reason}")]
    private static partial void LogPublishFailed(ILogger logger, string reason);

    [LoggerMessage(EventId = 7641, Level = LogLevel.Information, Message = "Analytics rollup publication skipped {Count} hours of deleted projects")]
    private static partial void LogProjectsGone(ILogger logger, int count);
}
