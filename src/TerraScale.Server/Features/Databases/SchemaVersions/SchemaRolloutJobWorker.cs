namespace TerraScale.Server.Features.Databases.SchemaVersions;

public sealed partial class SchemaRolloutJobWorker(
    SchemaRolloutJobs jobs,
    TimeProvider timeProvider,
    ILogger<SchemaRolloutJobWorker> logger) : BackgroundService
{
    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan FailureDelay = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var delay = await StepAsync(stoppingToken);
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, timeProvider, stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async ValueTask<TimeSpan> StepAsync(CancellationToken stoppingToken)
    {
        try
        {
            var outcome = await jobs.StepAsync(stoppingToken);
            return outcome switch
            {
                SchemaJobStepDone => TimeSpan.Zero,
                SchemaJobStepIdle => IdleDelay,
                SchemaJobStepDeferred deferred => Deferred(deferred.Reason),
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            LogFaulted(logger, ex);
            return FailureDelay;
        }
    }

    private TimeSpan Deferred(string reason)
    {
        LogDeferred(logger, reason);
        return FailureDelay;
    }

    [LoggerMessage(EventId = 8421, Level = LogLevel.Warning, Message = "A schema rollout job paused for 30 seconds and will resume from its last committed page: {Reason}")]
    private static partial void LogDeferred(ILogger logger, string reason);

    [LoggerMessage(EventId = 8422, Level = LogLevel.Error, Message = "A schema rollout job step failed unexpectedly; it resumes from its last committed page")]
    private static partial void LogFaulted(ILogger logger, Exception exception);
}
