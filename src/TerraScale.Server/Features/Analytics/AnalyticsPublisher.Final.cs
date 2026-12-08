namespace TerraScale.Server.Features.Analytics;

public readonly record struct FinalPublished(int Rollups, long StoppedAt, long PublishedThrough);

public readonly record struct FinalSkipped(string Reason);

public readonly union FinalPublicationOutcome(FinalPublished, FinalSkipped, AnalyticsStorageFailure);

public sealed partial class AnalyticsPublisher
{
    public async ValueTask PublishFinalAsync(CancellationToken cancellationToken)
    {
        var started = timeProvider.GetTimestamp();
        FinalPublicationOutcome outcome;
        try
        {
            outcome = await FinalAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            outcome = new FinalSkipped("the shutdown budget ran out before the open periods were published");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            LogFinalCrashed(logger, exception);
            return;
        }

        var elapsed = (long)timeProvider.GetElapsedTime(started).TotalMilliseconds;
        _ = outcome switch
        {
            FinalPublished published => Report(published, elapsed),
            FinalSkipped skipped => Report(skipped.Reason, elapsed),
            AnalyticsStorageFailure failure => Report(failure.Message, elapsed),
        };
    }

    private bool Report(FinalPublished published, long elapsed)
    {
        LogFinalPublished(logger, published.Rollups, published.StoppedAt, published.PublishedThrough, elapsed);
        return true;
    }

    private bool Report(string reason, long elapsed)
    {
        LogFinalSkipped(logger, elapsed, reason);
        return false;
    }

    private async ValueTask<FinalPublicationOutcome> FinalAsync(CancellationToken cancellationToken)
    {
        var unconfirmed = discovery.GetPeers()
            .Where(peer => !(_answeredCurrent.TryGetValue(peer.Node, out var current) && current))
            .Select(static peer => peer.Node)
            .ToArray();
        if (unconfirmed.Length > 0)
        {
            return new FinalSkipped($"no current-build answer since start from {string.Join(", ", unconfirmed)}");
        }

        var watermarks = await rollups.ReadWatermarksAsync(cancellationToken);
        return watermarks switch
        {
            IReadOnlyDictionary<string, NodeWatermark> marks => await FinalAsync(marks.TryGetValue(config.Node, out var own) ? own : null, cancellationToken),
            AnalyticsStorageFailure failure => failure,
        };
    }

    private async ValueTask<FinalPublicationOutcome> FinalAsync(NodeWatermark? own, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        if ((!_seeded && !await SeedAsync(own, now, cancellationToken)) || !await CollectionsAsync(cancellationToken))
        {
            return new FinalSkipped("the metrics store or the rollup collections were not ready");
        }

        var stoppedAt = now.ToUnixTimeSeconds();
        var through = AnalyticsWindow.Floor(stoppedAt, AnalyticsStore.DayStep) + AnalyticsStore.DayStep;
        var published = 0;
        while (true)
        {
            var backlog = await store.ReadPublishBacklogAsync(through, BatchRollups, cancellationToken);
            var (pending, failure) = backlog switch
            {
                PublishBacklog found => (found.Rollups, (AnalyticsStorageFailure?)null),
                AnalyticsStorageFailure failed => ([], failed),
            };
            if (failure is { } readFailure)
            {
                return readFailure;
            }

            if (pending.Count > 0 && !await PublishRollupsAsync(pending, cancellationToken))
            {
                return new FinalSkipped("an open period could not be published");
            }

            published += pending.Count;
            if (pending.Count < BatchRollups)
            {
                break;
            }
        }

        var closedBefore = AnalyticsWindow.Floor((now - config.PublishGrace).ToUnixTimeSeconds(), AnalyticsStore.HourStep);
        if (!await WriteMarksAsync(own, closedBefore, cancellationToken))
        {
            return new FinalSkipped("the watermark of closed periods could not be written");
        }

        return await rollups.WriteStopAsync(stoppedAt, through, cancellationToken) switch
        {
            null => new FinalPublished(published, stoppedAt, through),
            { } failure => failure,
        };
    }

    [LoggerMessage(EventId = 7646, Level = LogLevel.Information, Message = "Analytics published {Rollups} rollups of open periods at shutdown; stopped at epoch {StoppedAt}, complete through epoch {Through}, in {ElapsedMs} ms")]
    private static partial void LogFinalPublished(ILogger logger, int rollups, long stoppedAt, long through, long elapsedMs);

    [LoggerMessage(EventId = 7647, Level = LogLevel.Warning, Message = "Analytics did not publish its open periods at shutdown after {ElapsedMs} ms; if this node does not return, its open hour is reported missing: {Reason}")]
    private static partial void LogFinalSkipped(ILogger logger, long elapsedMs, string reason);

    [LoggerMessage(EventId = 7648, Level = LogLevel.Error, Message = "Analytics publication of open periods at shutdown crashed")]
    private static partial void LogFinalCrashed(ILogger logger, Exception exception);
}
