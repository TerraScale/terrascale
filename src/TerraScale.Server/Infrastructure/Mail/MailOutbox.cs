using System.Threading.Channels;

namespace TerraScale.Server.Infrastructure.Mail;

public sealed partial class MailOutbox(IMailer mailer, ILogger<MailOutbox> logger) : BackgroundService
{
    public const int Capacity = 1024;
    public const int BulkLimit = 768;

    private readonly Channel<OutgoingMail> _queue = Channel.CreateBounded<OutgoingMail>(new BoundedChannelOptions(Capacity)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
        SingleWriter = false,
    });

    public bool IsConfigured => mailer.IsConfigured;

    public bool TryEnqueue(OutgoingMail mail)
    {
        ArgumentNullException.ThrowIfNull(mail);
        if (_queue.Writer.TryWrite(mail))
        {
            return true;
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

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var mail in _queue.Reader.ReadAllAsync(stoppingToken))
            {
                await DeliverAsync(mail, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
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

    [LoggerMessage(Level = LogLevel.Error, Message = "Transactional email delivery crashed")]
    private static partial void LogCrashed(ILogger logger, Exception exception);
}
