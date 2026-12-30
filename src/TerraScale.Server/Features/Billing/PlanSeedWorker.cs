using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Billing;

public sealed partial class PlanSeedWorker(
    BillingStore billing,
    TimeProvider timeProvider,
    ILogger<PlanSeedWorker> logger,
    ReplicationCoordinator? replication = null) : BackgroundService
{
    private static readonly TimeSpan SyncPoll = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);

    private const int EventCheckEvery = 30;

    private readonly HashSet<string> _reported = new(StringComparer.Ordinal);
    private int _checks;
    private volatile bool _complete;

    public bool Complete => _complete;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (replication is { InitialSyncComplete: false })
        {
            await Task.Delay(SyncPoll, timeProvider, stoppingToken);
        }

        while (!_complete)
        {
            _complete = await SeedAsync(stoppingToken);
            if (!_complete)
            {
                await Task.Delay(RetryDelay, timeProvider, stoppingToken);
            }
        }

        while (true)
        {
            await CheckAsync(stoppingToken);
            await Task.Delay(CheckInterval, timeProvider, stoppingToken);
        }
    }

    private async ValueTask<bool> SeedAsync(CancellationToken stoppingToken)
    {
        try
        {
            await billing.SeedMissingPlansAsync(stoppingToken);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            LogSeedFailed(logger, exception);
            return false;
        }
    }

    private async ValueTask CheckAsync(CancellationToken stoppingToken)
    {
        try
        {
            switch (await billing.CheckPlansAsync(readEvents: _checks % EventCheckEvery == 0, stoppingToken))
            {
                case PlansChecked found:
                    _checks++;
                    Report(found);
                    break;
                case BillingStorageError error:
                    LogCheckFailed(logger, error.Message, null);
                    break;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            LogCheckFailed(logger, exception.Message, exception);
        }
    }

    private void Report(PlansChecked found)
    {
        if (found.Kept > 0)
        {
            LogKept(logger, found.Kept);
        }

        if (found.FormerIds > 0)
        {
            LogFormer(logger, found.FormerIds);
        }

        foreach (var id in found.Unknown.Where(_reported.Add))
        {
            LogUnknown(logger, id);
        }
    }

    [LoggerMessage(EventId = 7690, Level = LogLevel.Warning, Message = "Wrote {Count} plans again: another server made its own rows for them, and subscriptions here use these")]
    private static partial void LogKept(ILogger logger, int count);

    [LoggerMessage(EventId = 7692, Level = LogLevel.Warning, Message = "Payment events name {Count} plan rows that are gone; they are read as the present rows of the same plans")]
    private static partial void LogFormer(ILogger logger, int count);

    [LoggerMessage(EventId = 7693, Level = LogLevel.Warning, Message = "Payment events name the plan row {PlanId}, which is gone, and none of them tells which plan it was; the next answer of the payment service sets it right")]
    private static partial void LogUnknown(ILogger logger, string planId);

    [LoggerMessage(EventId = 7691, Level = LogLevel.Error, Message = "The plans and the payment events could not be checked, so an account whose plan row is gone can be on the free plan here; the server goes on and checks again in a minute: {Reason}")]
    private static partial void LogCheckFailed(ILogger logger, string reason, Exception? exception);

    [LoggerMessage(EventId = 7694, Level = LogLevel.Error, Message = "The default plans could not be made; the server is not ready until they are, and tries again in a few seconds")]
    private static partial void LogSeedFailed(ILogger logger, Exception exception);
}
