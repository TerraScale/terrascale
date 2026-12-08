using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed partial class DeletedAccountSweeper(DeletedAccounts deleted, TimeProvider timeProvider, ILogger<DeletedAccountSweeper> logger) : BackgroundService
{
    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await deleted.WhenLoadedAsync(stoppingToken);
            await foreach (var sweep in deleted.Sweeps.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await RunAsync(sweep, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                {
                    LogSweepFaulted(logger, ex);
                    RetryLater(sweep, stoppingToken);
                }
                catch (OperationCanceledException ex) when (!stoppingToken.IsCancellationRequested)
                {
                    LogSweepFaulted(logger, ex);
                    RetryLater(sweep, stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async ValueTask RunAsync(DeletedAccountSweep sweep, CancellationToken cancellationToken)
    {
        switch (sweep)
        {
            case ScanDeletedAccounts:
                await ScanAsync(sweep, cancellationToken);
                break;
            case EraseDeletedAccount erase:
                await EraseAsync(sweep, erase.UserId, cancellationToken);
                break;
        }
    }

    private async ValueTask ScanAsync(DeletedAccountSweep sweep, CancellationToken cancellationToken)
    {
        var found = await deleted.ResurrectedAsync(cancellationToken);
        switch (found)
        {
            case IReadOnlyList<string> userIds:
                foreach (var userId in userIds)
                {
                    await EraseAsync(new EraseDeletedAccount(userId), userId, cancellationToken);
                }

                break;
            case SystemStorageError failure:
                LogFailed(logger, "every deleted account", failure.Message);
                RetryLater(sweep, cancellationToken);
                break;
        }
    }

    private async ValueTask EraseAsync(DeletedAccountSweep sweep, string userId, CancellationToken cancellationToken)
    {
        var erased = await deleted.EraseAsync(userId, cancellationToken);
        if (erased is SystemStorageError failure)
        {
            LogFailed(logger, userId, failure.Message);
            RetryLater(sweep, cancellationToken);
        }
    }

    private void RetryLater(DeletedAccountSweep sweep, CancellationToken cancellationToken) =>
        _ = Task.Delay(RetryDelay, timeProvider, cancellationToken)
            .ContinueWith(_ => deleted.Sweep(sweep), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);

    [LoggerMessage(EventId = 7342, Level = LogLevel.Warning, Message = "Could not remove the user row of deleted account {UserId} again; retrying in 30 seconds: {Reason}")]
    private static partial void LogFailed(ILogger logger, string userId, string reason);

    [LoggerMessage(EventId = 7343, Level = LogLevel.Error, Message = "Removing a deleted account's user row again failed unexpectedly; retrying in 30 seconds")]
    private static partial void LogSweepFaulted(ILogger logger, Exception exception);
}
