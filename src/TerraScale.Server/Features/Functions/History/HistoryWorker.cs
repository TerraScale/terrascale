using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Functions.History;

public sealed partial class HistoryWorker(
    FunctionHistory history,
    HistoryStore store,
    FunctionStore functions,
    Api.FunctionIdempotency idempotency,
    Host.FunctionEgress egress,
    SystemStore system,
    PlatformEventBus events,
    TimeProvider time,
    ILogger<HistoryWorker> logger) : BackgroundService
{
    public static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var subscription = events.Subscribe(OnEvent);
        var flushing = FlushLoopAsync(stoppingToken);
        var egressing = EgressLoopAsync(stoppingToken);
        using var timer = new PeriodicTimer(SweepInterval, time);
        try
        {
            do
            {
                await SweepAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }

        await flushing;
        await egressing;
    }

    private async Task EgressLoopAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30), time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await FlushEgressAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }

        await FlushEgressAsync(CancellationToken.None);
    }

    private async ValueTask FlushEgressAsync(CancellationToken cancellationToken)
    {
        try
        {
            await egress.FlushAsync(cancellationToken);
        }
        catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
        {
            LogFault(logger, "egress flush", error.GetType().Name);
        }
    }

    private async Task FlushLoopAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await history.FlushAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                LogFault(logger, "flush", error.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(1), time, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    private async ValueTask SweepAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (File.Exists(store.DatabasePath))
            {
                await store.ExpireAsync(cancellationToken);
            }

            await idempotency.SweepAsync(cancellationToken);
            if (!File.Exists(store.DatabasePath))
            {
                return;
            }

            foreach (var projectId in await store.ProjectsAsync(cancellationToken))
            {
                switch (await system.GetProjectAsync(projectId, cancellationToken))
                {
                    case ProjectInfo:
                        await SweepFunctionsAsync(projectId, cancellationToken);
                        break;
                    case SystemNotFound when await system.IsProjectMarkedDeletedAsync(projectId, cancellationToken):
                        await store.PurgeAsync(projectId, null, cancellationToken);
                        await idempotency.PurgeProjectAsync(projectId, cancellationToken);
                        break;
                    case SystemNotFound or SystemStorageError:
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            LogFault(logger, "sweep", error.GetType().Name);
        }
    }

    private async ValueTask SweepFunctionsAsync(string projectId, CancellationToken cancellationToken)
    {
        foreach (var function in await store.FunctionsAsync(projectId, cancellationToken))
        {
            if (await functions.GetAsync<FunctionRecord>(FunctionStore.Functions, FunctionService.FunctionId(projectId, function), cancellationToken) is StoreMissing)
            {
                await store.PurgeAsync(projectId, function, cancellationToken);
            }
        }
    }

    private void OnEvent(PlatformEvent platformEvent)
    {
        if (platformEvent is ProjectDeletedEvent deleted)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await store.PurgeAsync(deleted.ProjectId, null, CancellationToken.None);
                    await idempotency.PurgeProjectAsync(deleted.ProjectId, CancellationToken.None);
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    LogFault(logger, "project purge", error.GetType().Name);
                }
            });
        }
    }

    [LoggerMessage(EventId = 9403, Level = LogLevel.Warning, Message = "Functions history {Step} failed with {Fault}")]
    private static partial void LogFault(ILogger logger, string step, string fault);
}
