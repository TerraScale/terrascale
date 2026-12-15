using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Tenancy;

public sealed partial class PersonalTenantWorker(
    PersonalTenants tenants,
    TenantAuthority authority,
    PersonalTenantJobs jobs,
    SystemStore systemStore,
    TimeProvider timeProvider,
    ILogger<PersonalTenantWorker> logger) : BackgroundService
{
    private const int DueBatch = 100;
    private const int BackfillPage = 200;

    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FailureDelay = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var observation = systemStore.ObserveIssuedSessions(tenants.ConsoleSessionIssued);
        try
        {
            if (authority.Resolve() is TenantAuthorityLocal)
            {
                await Task.WhenAll(ConsumeAsync(stoppingToken), SweepAsync(stoppingToken), BackfillAsync(stoppingToken));
            }
            else
            {
                await ConsumeAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task ConsumeAsync(CancellationToken stoppingToken)
    {
        await foreach (var signal in tenants.Work.ReadAllAsync(stoppingToken))
        {
            await ProcessAsync(signal, stoppingToken);
        }
    }

    private async Task SweepAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(SweepInterval, timeProvider);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            var due = await jobs.DueAsync(DueBatch, stoppingToken);
            switch (due)
            {
                case IReadOnlyList<PersonalTenantJob> items:
                    foreach (var job in items)
                    {
                        await ProcessAsync(job.Signal, stoppingToken);
                    }

                    break;
                case SystemStorageError error:
                    LogSweepFailed(logger, error.Message);
                    break;
            }
        }
    }

    private async Task BackfillAsync(CancellationToken stoppingToken)
    {
        await tenants.ConsoleWorkspaceReady.WaitAsync(stoppingToken);
        var progress = await LoadProgressAsync(stoppingToken);
        while (!progress.Completed)
        {
            var page = await systemStore.ListConsoleUsersAsync(progress.Cursor, BackfillPage, stoppingToken);
            switch (page)
            {
                case ConsoleUserPage users:
                    foreach (var user in users.Users)
                    {
                        await ProcessAsync(PersonalTenants.ConsoleSignal(user.Id), stoppingToken);
                    }

                    progress = new PersonalBackfillProgress(users.NextCursor, users.NextCursor is null);
                    await SaveProgressAsync(progress, stoppingToken);
                    break;
                case SystemStorageError error:
                    LogBackfillFailed(logger, error.Message);
                    await Task.Delay(FailureDelay, timeProvider, stoppingToken);
                    break;
            }
        }

        LogBackfillComplete(logger);
    }

    private async ValueTask<PersonalBackfillProgress> LoadProgressAsync(CancellationToken stoppingToken)
    {
        while (true)
        {
            var loaded = await jobs.ConsoleBackfillAsync(stoppingToken);
            switch (loaded)
            {
                case PersonalBackfillProgress progress:
                    return progress;
                case SystemStorageError error:
                    LogBackfillFailed(logger, error.Message);
                    await Task.Delay(FailureDelay, timeProvider, stoppingToken);
                    break;
            }
        }
    }

    private async ValueTask SaveProgressAsync(PersonalBackfillProgress progress, CancellationToken stoppingToken)
    {
        var saved = await jobs.SaveConsoleBackfillAsync(progress, stoppingToken);
        switch (saved)
        {
            case PersonalTenantJobSaved:
                break;
            case SystemStorageError error:
                LogBackfillFailed(logger, error.Message);
                break;
        }
    }

    private async ValueTask ProcessAsync(PersonalTenantSignal signal, CancellationToken stoppingToken)
    {
        try
        {
            var outcome = await tenants.EnsureAsync(signal, stoppingToken);
            await tenants.SettleAsync(signal, outcome, stoppingToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            LogFaulted(logger, PersonalTenants.TenantIdOf(signal), ex);
            await tenants.SettleAsync(signal, new PersonalTenantRetry("Provisioning failed unexpectedly.", false, PersonalIssueReasons.Unexpected), stoppingToken);
        }
    }

    [LoggerMessage(EventId = 7364, Level = LogLevel.Warning, Message = "Could not read due personal tenant jobs: {Reason}")]
    private static partial void LogSweepFailed(ILogger logger, string reason);

    [LoggerMessage(EventId = 7365, Level = LogLevel.Warning, Message = "Console personal tenant backfill paused; retrying in 30 seconds: {Reason}")]
    private static partial void LogBackfillFailed(ILogger logger, string reason);

    [LoggerMessage(EventId = 7366, Level = LogLevel.Information, Message = "Console personal tenant backfill is complete")]
    private static partial void LogBackfillComplete(ILogger logger);

    [LoggerMessage(EventId = 7367, Level = LogLevel.Error, Message = "Provisioning personal tenant {TenantId} failed unexpectedly; it will be retried")]
    private static partial void LogFaulted(ILogger logger, string tenantId, Exception exception);
}
