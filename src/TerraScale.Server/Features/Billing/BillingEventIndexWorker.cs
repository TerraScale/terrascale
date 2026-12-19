namespace TerraScale.Server.Features.Billing;

public sealed partial class BillingEventIndexWorker(
    BillingStore billingStore,
    TimeProvider timeProvider,
    ILogger<BillingEventIndexWorker> logger) : BackgroundService
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PassInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);
    private const int ProgressEvery = 10_000;

    private readonly record struct SweepStep(int Indexed, string? Next, string? Failure);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(InitialDelay, timeProvider, stoppingToken);
            while (true)
            {
                try
                {
                    await RunPassAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    LogSweepFailed(logger, "unexpected", 0, (int)RetryDelay.TotalSeconds, ex.Message);
                    await Task.Delay(RetryDelay, timeProvider, stoppingToken);
                    continue;
                }

                await Task.Delay(PassInterval, timeProvider, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async ValueTask RunPassAsync(CancellationToken cancellationToken)
    {
        var started = timeProvider.GetTimestamp();
        string? cursor = null;
        var indexed = 0;
        var reported = 0;
        while (true)
        {
            var batch = await billingStore.IndexStoredEventsBatchAsync(cursor, cancellationToken);
            var step = batch switch
            {
                StoredEventsIndexed done => new SweepStep(done.Indexed, done.NextCursor, null),
                BillingStorageError error => new SweepStep(0, cursor, error.Message),
            };
            if (step.Failure is { } reason)
            {
                LogSweepFailed(logger, cursor ?? "start", indexed, (int)RetryDelay.TotalSeconds, reason);
                await Task.Delay(RetryDelay, timeProvider, cancellationToken);
                continue;
            }

            indexed += step.Indexed;
            cursor = step.Next;
            if (indexed - reported >= ProgressEvery)
            {
                LogSweepProgress(logger, indexed, cursor ?? "end");
                reported = indexed;
            }

            if (step.Next is null)
            {
                var elapsedMs = (long)timeProvider.GetElapsedTime(started).TotalMilliseconds;
                if (indexed > 0)
                {
                    LogSweepFinished(logger, indexed, elapsedMs);
                }

                return;
            }
        }
    }

    [LoggerMessage(EventId = 7629, Level = LogLevel.Information, Message = "Stripe event extraction sweep: {Indexed} stored events extracted so far in this pass, cursor {Cursor}")]
    private static partial void LogSweepProgress(ILogger logger, int indexed, string cursor);

    [LoggerMessage(EventId = 7630, Level = LogLevel.Information, Message = "Stripe event extraction sweep finished a pass: {Indexed} stored events extracted in {ElapsedMs} ms")]
    private static partial void LogSweepFinished(ILogger logger, int indexed, long elapsedMs);

    [LoggerMessage(EventId = 7631, Level = LogLevel.Warning, Message = "Stripe event extraction sweep failed after cursor {Cursor} with {Indexed} extracted in this pass; it resumes from the same cursor in {RetrySeconds} s: {Reason}")]
    private static partial void LogSweepFailed(ILogger logger, string cursor, int indexed, int retrySeconds, string reason);
}
