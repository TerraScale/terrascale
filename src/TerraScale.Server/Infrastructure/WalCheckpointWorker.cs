using System.Globalization;
using TerraScale.Engine;

namespace TerraScale.Server.Infrastructure;

public sealed partial class WalCheckpointWorker(
    DocumentEngine engine,
    TimeSpan interval,
    TimeProvider timeProvider,
    ILogger<WalCheckpointWorker> logger) : BackgroundService
{
    public const string IntervalVariable = "TS_WAL_CHECKPOINT_INTERVAL_SECONDS";

    public const int DefaultIntervalSeconds = 5;

    private static readonly TimeSpan ShutdownBudget = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan QuietFor = TimeSpan.FromSeconds(5);
    private const int MaxLoggedFailures = 5;

    public static TimeSpan ReadInterval() =>
        int.TryParse(Environment.GetEnvironmentVariable(IntervalVariable), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) && seconds >= 0
            ? TimeSpan.FromSeconds(seconds)
            : TimeSpan.FromSeconds(DefaultIntervalSeconds);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (interval <= TimeSpan.Zero)
        {
            LogPeriodicDisabled(logger);
            return;
        }

        using var timer = new PeriodicTimer(interval, timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await RunAsync(truncate: false, stoppingToken);
                await MigrateLegacyVacuumAsync(stoppingToken);
                await RestAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        using var timeout = new CancellationTokenSource(ShutdownBudget, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            await RunAsync(truncate: true, linked.Token);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            LogShutdownCheckpointTimedOut(logger);
        }
    }

    private async ValueTask MigrateLegacyVacuumAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (await engine.TryMigrateLegacyAutoVacuumAsync(cancellationToken) is { } migrated)
            {
                const double bytesPerMiB = 1024.0 * 1024.0;
                LogLegacyAutoVacuumMigrated(
                    logger,
                    migrated.DatabaseKey,
                    migrated.BytesBefore / bytesPerMiB,
                    migrated.BytesAfter / bytesPerMiB,
                    migrated.ReclaimedBytes / bytesPerMiB);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            LogLegacyAutoVacuumCrashed(logger, exception);
        }
    }

    private async ValueTask RestAsync(CancellationToken cancellationToken)
    {
        try
        {
            await engine.RestQuietDatabasesAsync(QuietFor, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            LogRestCrashed(logger, exception);
        }
    }

    private async ValueTask RunAsync(bool truncate, CancellationToken cancellationToken)
    {
        while (engine.TryTakeLeftTransaction(out var databaseKey))
        {
            LogLeftTransaction(logger, databaseKey);
        }

        try
        {
            var report = await engine.CheckpointAllOpenDatabasesAsync(truncate, cancellationToken);
            if (truncate)
            {
                LogShutdownCheckpoint(logger, report.Checked, report.Busy, report.Failed, report.WalBytesBefore, report.WalBytesAfter);
            }
            else if (report.Failed > 0)
            {
                LogCheckpointFailures(logger, report.Failed, report.Total);
                var shown = Math.Min(report.Failures.Count, MaxLoggedFailures);
                for (var i = 0; i < shown; i++)
                {
                    var failure = report.Failures[i];
                    LogCheckpointFailureDetail(logger, failure.DatabaseKey, failure.Detail);
                }

                if (report.Failures.Count > shown)
                {
                    LogCheckpointMoreFailures(logger, report.Failures.Count - shown);
                }
            }
            else
            {
                LogCheckpoint(logger, report.Checked, report.Busy, report.WalBytesBefore, report.WalBytesAfter);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            LogCheckpointCrashed(logger, exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Periodic WAL checkpoints are disabled (" + IntervalVariable + "=0)")]
    private static partial void LogPeriodicDisabled(ILogger logger);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Passive WAL checkpoint over {Checked} databases ({Busy} incomplete), WAL {Before} -> {After} bytes")]
    private static partial void LogCheckpoint(ILogger logger, int @checked, int busy, long before, long after);

    [LoggerMessage(EventId = 9030, Level = LogLevel.Warning, Message = "Passive WAL checkpoint failed on {Failed} of {Total} databases")]
    private static partial void LogCheckpointFailures(ILogger logger, int failed, int total);

    [LoggerMessage(EventId = 9031, Level = LogLevel.Warning, Message = "Passive WAL checkpoint failed on database {DatabaseKey}: {Detail}")]
    private static partial void LogCheckpointFailureDetail(ILogger logger, string databaseKey, string detail);

    [LoggerMessage(EventId = 9032, Level = LogLevel.Warning, Message = "Passive WAL checkpoint had {Count} additional failures not listed above")]
    private static partial void LogCheckpointMoreFailures(ILogger logger, int count);

    [LoggerMessage(EventId = 9033, Level = LogLevel.Information, Message = "Migrated database {DatabaseKey} from legacy auto_vacuum to INCREMENTAL ({BeforeMiB:F1} -> {AfterMiB:F1} MiB, reclaimed {ReclaimedMiB:F1} MiB)")]
    private static partial void LogLegacyAutoVacuumMigrated(ILogger logger, string databaseKey, double beforeMiB, double afterMiB, double reclaimedMiB);

    [LoggerMessage(Level = LogLevel.Error, Message = "Legacy auto_vacuum migration pass crashed")]
    private static partial void LogLegacyAutoVacuumCrashed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Shutdown WAL checkpoint truncated {Checked} databases ({Busy} busy, {Failed} failed), WAL {Before} -> {After} bytes")]
    private static partial void LogShutdownCheckpoint(ILogger logger, int @checked, int busy, int failed, long before, long after);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Shutdown WAL checkpoint ran out of time")]
    private static partial void LogShutdownCheckpointTimedOut(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "WAL checkpoint pass crashed")]
    private static partial void LogCheckpointCrashed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Closing the spare connections of quiet databases crashed")]
    private static partial void LogRestCrashed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "A connection of database {DatabaseKey} came back with an open transaction, which was rolled back")]
    private static partial void LogLeftTransaction(ILogger logger, string databaseKey);
}
