using TerraScale.Server.Features.Tenancy;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed partial class DeletedAccountSweeper(
    DeletedAccounts deleted,
    PersonalTenants personalTenants,
    TimeProvider timeProvider,
    ILogger<DeletedAccountSweeper> logger) : BackgroundService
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

    private ValueTask RunAsync(DeletedAccountSweep sweep, CancellationToken cancellationToken) => sweep switch
    {
        ScanDeletedAccounts => ScanAsync(sweep, cancellationToken),
        EraseDeletedAccount erase => EraseAsync(sweep, erase.UserId, cancellationToken),
    };

    private async ValueTask ScanAsync(DeletedAccountSweep sweep, CancellationToken cancellationToken)
    {
        var found = await deleted.ResurrectedAsync(cancellationToken);
        await (found switch
        {
            IReadOnlyList<string> userIds => EraseAllAsync(userIds, cancellationToken),
            SystemStorageError failure => FailAsync(sweep, "every deleted account", failure.Message, cancellationToken),
        });
    }

    private async ValueTask EraseAllAsync(IReadOnlyList<string> userIds, CancellationToken cancellationToken)
    {
        foreach (var userId in userIds)
        {
            await EraseAsync(new EraseDeletedAccount(userId), userId, cancellationToken);
        }
    }

    private async ValueTask EraseAsync(DeletedAccountSweep sweep, string userId, CancellationToken cancellationToken)
    {
        var erased = await deleted.EraseAsync(userId, cancellationToken);
        await (erased switch
        {
            bool => ErasePersonalAsync(sweep, userId, cancellationToken),
            SystemStorageError failure => FailAsync(sweep, userId, failure.Message, cancellationToken),
        });
    }

    private async ValueTask ErasePersonalAsync(DeletedAccountSweep sweep, string userId, CancellationToken cancellationToken)
    {
        var erased = await personalTenants.EraseConsoleAsync(userId, cancellationToken);
        await (erased switch
        {
            PersonalTenantErased => ValueTask.CompletedTask,
            SystemStorageError failure => FailPersonalAsync(sweep, userId, failure.Message, cancellationToken),
        });
    }

    private ValueTask FailAsync(DeletedAccountSweep sweep, string subject, string reason, CancellationToken cancellationToken)
    {
        LogFailed(logger, subject, reason);
        RetryLater(sweep, cancellationToken);
        return ValueTask.CompletedTask;
    }

    private ValueTask FailPersonalAsync(DeletedAccountSweep sweep, string userId, string reason, CancellationToken cancellationToken)
    {
        LogPersonalFailed(logger, userId, reason);
        RetryLater(sweep, cancellationToken);
        return ValueTask.CompletedTask;
    }

    private void RetryLater(DeletedAccountSweep sweep, CancellationToken cancellationToken) =>
        _ = Task.Delay(RetryDelay, timeProvider, cancellationToken)
            .ContinueWith(_ => deleted.Sweep(sweep), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);

    [LoggerMessage(EventId = 7342, Level = LogLevel.Warning, Message = "Could not remove the user row of deleted account {UserId} again; retrying in 30 seconds: {Reason}")]
    private static partial void LogFailed(ILogger logger, string userId, string reason);

    [LoggerMessage(EventId = 7368, Level = LogLevel.Warning, Message = "Could not remove the personal console database of deleted account {UserId}; retrying in 30 seconds: {Reason}")]
    private static partial void LogPersonalFailed(ILogger logger, string userId, string reason);

    [LoggerMessage(EventId = 7343, Level = LogLevel.Error, Message = "Removing a deleted account's user row again failed unexpectedly; retrying in 30 seconds")]
    private static partial void LogSweepFaulted(ILogger logger, Exception exception);
}
