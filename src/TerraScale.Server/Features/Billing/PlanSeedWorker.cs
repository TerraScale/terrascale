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

        while (true)
        {
            var failure = await RunAsync(stoppingToken);
            if (failure is not null)
            {
                LogFailed(logger, failure);
            }

            await Task.Delay(failure is null ? CheckInterval : RetryDelay, timeProvider, stoppingToken);
        }
    }

    private async ValueTask<string?> RunAsync(CancellationToken stoppingToken)
    {
        try
        {
            if (!_complete)
            {
                await billing.SeedMissingPlansAsync(stoppingToken);
            }

            var outcome = await billing.CheckPlansAsync(readEvents: _checks++ % EventCheckEvery == 0, stoppingToken);
            _complete = true;
            return outcome switch
            {
                PlansChecked found => Report(found),
                BillingStorageError error => error.Message,
            };
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            return exception.Message;
        }
    }

    private string? Report(PlansChecked found)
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

        return null;
    }

    [LoggerMessage(EventId = 7690, Level = LogLevel.Warning, Message = "Wrote {Count} plans again: another server made its own rows for them, and subscriptions here use these")]
    private static partial void LogKept(ILogger logger, int count);

    [LoggerMessage(EventId = 7692, Level = LogLevel.Warning, Message = "Payment events name {Count} plan rows that are gone; they are read as the present rows of the same plans")]
    private static partial void LogFormer(ILogger logger, int count);

    [LoggerMessage(EventId = 7693, Level = LogLevel.Warning, Message = "Payment events name the plan row {PlanId}, which is gone, and none of them tells which plan it was; the next answer of the payment service sets it right")]
    private static partial void LogUnknown(ILogger logger, string planId);

    [LoggerMessage(EventId = 7691, Level = LogLevel.Warning, Message = "The plans could not be checked and are tried again: {Reason}")]
    private static partial void LogFailed(ILogger logger, string reason);
}
