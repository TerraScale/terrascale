using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Transfers;

public sealed partial class TransferWorker(
    TransferStore store,
    TransferService transfers,
    TransferSwitch switcher,
    TransferMail mail,
    TransferGate gate,
    TransferCancelWishes wishes,
    ProjectRouter router,
    ProjectAuthority authority,
    TimeProvider time,
    ILogger<TransferWorker> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan ReminderBeforeEnd = TimeSpan.FromDays(2);
    public static readonly TimeSpan AcceptingTimeout = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan FollowupWindow = TimeSpan.FromDays(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(Interval, time, stoppingToken);
                await ForwardCancelsAsync(stoppingToken);
                if (!authority.IsLocalAuthority)
                {
                    continue;
                }

                if (await TickAsync(stoppingToken) is { } failure)
                {
                    LogTickFailed(logger, failure.Message);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public async ValueTask<SystemStorageError?> TickAsync(CancellationToken cancellationToken)
    {
        var open = await store.ListOpenAsync(cancellationToken);
        if (open is SystemStorageError failure)
        {
            return failure;
        }

        var now = time.GetUtcNow();
        foreach (var transfer in open is IReadOnlyList<ProjectTransfer> list ? list : [])
        {
            using var lease = await gate.EnterAsync(cancellationToken);
            switch (transfer.State)
            {
                case TransferStates.Pending when transfer.ExpiresAt <= now:
                    await transfers.ExpireAsync(transfer, cancellationToken);
                    break;
                case TransferStates.Pending when transfer.Reminded is null && transfer.ExpiresAt - ReminderBeforeEnd <= now:
                    await mail.ReminderAsync(transfer, cancellationToken);
                    await store.UpdateAsync(transfer, new Dictionary<string, object?> { ["reminded"] = "sent" }, cancellationToken);
                    break;
                case TransferStates.Accepting when (transfer.AcceptedAt ?? transfer.CreatedAt) + AcceptingTimeout <= now:
                    await transfers.RevertAcceptAsync(transfer, cancellationToken);
                    break;
                case TransferStates.Scheduled when transfer.SwitchAt is { } switchAt && switchAt <= now:
                    switch (await switcher.SwitchAsync(transfer, cancellationToken))
                    {
                        case SwitchCompleted:
                        case SwitchRescheduled:
                        case SwitchCancelled:
                            break;
                        case SystemStorageError s:
                            LogSwitchFailed(logger, transfer.Id, s.Message);
                            break;
                    }

                    break;
                case { }:
                    break;
            }
        }

        var completed = await store.ListCompletedSinceAsync(now - FollowupWindow, cancellationToken);
        foreach (var transfer in completed is IReadOnlyList<ProjectTransfer> done ? done : [])
        {
            using var lease = await gate.EnterAsync(cancellationToken);
            await switcher.FollowUpAsync(transfer, cancellationToken);
        }

        return null;
    }

    public async ValueTask ForwardCancelsAsync(CancellationToken cancellationToken)
    {
        var saved = wishes.List();
        if (saved.Count == 0)
        {
            return;
        }

        foreach (var wish in saved)
        {
            var reply = await router.RunAsync(TransferCancelWishes.Command(wish, authority.AuthorityNodeName), cancellationToken);
            switch (reply)
            {
                case { Status: StatusCodes.Status200OK }:
                case { Status: StatusCodes.Status404NotFound or StatusCodes.Status403Forbidden }:
                case { Status: StatusCodes.Status409Conflict, Code: "transfer_closed" }:
                    wishes.Remove(wish.TransferId);
                    LogForwarded(logger, wish.TransferId, reply.Status);
                    break;
                case { }:
                    break;
            }
        }
    }

    [LoggerMessage(EventId = 8373, Level = LogLevel.Information, Message = "Saved cancellation of transfer {TransferId} reached the project authority ({Status})")]
    private static partial void LogForwarded(ILogger logger, string transferId, int status);

    [LoggerMessage(EventId = 8371, Level = LogLevel.Warning, Message = "Transfer worker tick failed: {Reason}")]
    private static partial void LogTickFailed(ILogger logger, string reason);

    [LoggerMessage(EventId = 8372, Level = LogLevel.Warning, Message = "Transfer {TransferId} switch failed: {Reason}")]
    private static partial void LogSwitchFailed(ILogger logger, string transferId, string reason);
}
