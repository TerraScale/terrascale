using System.Threading.Channels;

namespace TerraScale.Server.Infrastructure.Mail;

public sealed partial class MailOutbox(IMailer mailer, TimeProvider timeProvider, ILogger<MailOutbox> logger) : BackgroundService
{
    public const int Capacity = 1024;
    public const int BulkLimit = 768;

    public static readonly TimeSpan DrainBudget = TimeSpan.FromSeconds(5);

    private readonly CancellationTokenSource _delivery = new(Timeout.InfiniteTimeSpan, timeProvider);

    private int _closed;

    private readonly Channel<OutgoingMail> _queue = Channel.CreateBounded<OutgoingMail>(new BoundedChannelOptions(Capacity)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
        SingleWriter = false,
    });

    public bool IsConfigured => mailer.IsConfigured;

    public int PendingCount => _queue.Reader.Count;

    public bool TryEnqueue(OutgoingMail mail)
    {
        ArgumentNullException.ThrowIfNull(mail);
        if (_queue.Writer.TryWrite(mail))
        {
            return true;
        }

        if (Volatile.Read(ref _closed) != 0)
        {
            LogQueueClosed(logger);
            return false;
        }

        LogQueueFull(logger, Capacity);
        return false;
    }

    public bool TryEnqueueBulk(OutgoingMail mail)
    {
        ArgumentNullException.ThrowIfNull(mail);
        if (_queue.Reader.Count >= BulkLimit)
        {
            LogQueueFull(logger, BulkLimit);
            return false;
        }

        return TryEnqueue(mail);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        Volatile.Write(ref _closed, 1);
        _queue.Writer.TryComplete();
        var pending = _queue.Reader.Count;
        if (pending > 0)
        {
            LogDraining(logger, pending);
        }

        _delivery.CancelAfter(DrainBudget);
        await base.StopAsync(cancellationToken);
        if (ExecuteTask is { IsCompleted: false })
        {
            await _delivery.CancelAsync();
        }

        if (_queue.Reader.Count > 0)
        {
            LogDrainIncomplete(logger, _queue.Reader.Count);
        }
    }

    public override void Dispose()
    {
        _delivery.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delivery = _delivery.Token;
        try
        {
            await foreach (var mail in _queue.Reader.ReadAllAsync(delivery))
            {
                await DeliverAsync(mail, delivery);
            }
        }
        catch (OperationCanceledException) when (delivery.IsCancellationRequested)
        {
        }
    }

    private async Task DeliverAsync(OutgoingMail mail, CancellationToken stoppingToken)
    {
        try
        {
            var outcome = await mailer.SendAsync(mail, stoppingToken);
            switch (outcome)
            {
                case MailSent:
                    LogSent(logger);
                    break;
                case MailDisabled disabled:
                    LogNotSent(logger, disabled.Reason);
                    break;
                case MailRejected rejected:
                    LogNotSent(logger, rejected.Reason);
                    break;
                case MailFailed failed:
                    LogNotSent(logger, failed.Reason);
                    break;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogCrashed(logger, exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Transactional email delivered")]
    private static partial void LogSent(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Transactional email not delivered: {Reason}")]
    private static partial void LogNotSent(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Transactional email queue is full ({Capacity}); message dropped")]
    private static partial void LogQueueFull(ILogger logger, int capacity);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Transactional email queue is closed for shutdown; message dropped")]
    private static partial void LogQueueClosed(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Draining {Pending} queued transactional emails before shutdown")]
    private static partial void LogDraining(ILogger logger, int pending);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Shutdown drain left {Pending} transactional emails undelivered")]
    private static partial void LogDrainIncomplete(ILogger logger, int pending);

    [LoggerMessage(Level = LogLevel.Error, Message = "Transactional email delivery crashed")]
    private static partial void LogCrashed(ILogger logger, Exception exception);
}
