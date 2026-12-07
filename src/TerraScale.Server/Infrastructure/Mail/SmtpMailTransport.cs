using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;

namespace TerraScale.Server.Infrastructure.Mail;

public sealed partial class SmtpMailTransport(
    MailConfig config,
    TimeProvider timeProvider,
    ILogger<SmtpMailTransport> logger) : IMailTransport
{
    public string Name => config.Smtp.ProviderName;

    public bool IsConfigured => config.Smtp.Enabled;

    public async ValueTask<MailSendOutcome> SendAsync(OutgoingMail mail, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(mail);
        if (MailHeaders.ValidateAddress(mail.To) is { } addressProblem)
        {
            return new MailRejected($"Recipient {addressProblem}.", ProviderSide: false);
        }

        if (MailHeaders.ValidateText(mail.Subject) is { } subjectProblem)
        {
            return new MailRejected($"Subject {subjectProblem}.", ProviderSide: false);
        }

        if (!IsConfigured)
        {
            return new MailDisabled("SMTP delivery is not configured.");
        }

        return await DeliverAsync(mail, cancellationToken);
    }

    private async ValueTask<MailSendOutcome> DeliverAsync(OutgoingMail mail, CancellationToken cancellationToken)
    {
        var smtp = config.Smtp;
        using var timeout = new CancellationTokenSource(config.StepTimeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            await using var session = await SmtpSession.ConnectAsync(
                smtp.Host,
                smtp.Port,
                smtp.ImplicitTls,
                timeout,
                config.StepTimeout,
                linked.Token);
            return await ConverseAsync(session, mail, linked.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            LogTimedOut(logger, Name);
            return new MailTransientFailure("SMTP server timed out.");
        }
        catch (Exception exception) when (exception is SocketException or IOException or AuthenticationException)
        {
            LogDeliveryFailed(logger, Name, exception.Message);
            return new MailTransientFailure($"SMTP delivery failed: {exception.Message}");
        }
    }

    private async ValueTask<MailSendOutcome> ConverseAsync(SmtpSession session, OutgoingMail mail, CancellationToken cancellationToken)
    {
        var greeting = await session.ReadReplyAsync(cancellationToken);
        if (greeting.Code != 220)
        {
            return ClassifyReply("greeting", greeting, providerSide: true);
        }

        var hello = await session.CommandAsync($"EHLO {MailHeaders.DomainOf(config.From)}", cancellationToken);
        if (hello.Code != 250)
        {
            return ClassifyReply("EHLO", hello, providerSide: true);
        }

        if (!session.IsEncrypted && config.Smtp.StartTls)
        {
            if (!hello.Advertises("STARTTLS"))
            {
                const string reason = "SMTP server does not offer STARTTLS; set TS_SMTP_STARTTLS=false only for trusted local relays.";
                LogProviderMisconfigured(logger, Name, reason);
                return new MailRejected(reason, ProviderSide: true);
            }

            var started = await session.CommandAsync("STARTTLS", cancellationToken);
            if (started.Code != 220)
            {
                return ClassifyReply("STARTTLS", started, providerSide: true);
            }

            await session.UpgradeAsync(cancellationToken);
            hello = await session.CommandAsync($"EHLO {MailHeaders.DomainOf(config.From)}", cancellationToken);
            if (hello.Code != 250)
            {
                return ClassifyReply("EHLO", hello, providerSide: true);
            }
        }

        if (config.Smtp.Username.Length > 0 && await AuthenticateAsync(session, hello, cancellationToken) is { } authFailure)
        {
            return authFailure;
        }

        return await TransferAsync(session, hello, mail, cancellationToken);
    }

    private async ValueTask<MailSendOutcome?> AuthenticateAsync(SmtpSession session, SmtpReply hello, CancellationToken cancellationToken)
    {
        var smtp = config.Smtp;
        if (!session.IsEncrypted && !IsLoopbackHost(smtp.Host))
        {
            const string reason = "Refusing to send SMTP credentials over an unencrypted connection.";
            LogProviderMisconfigured(logger, Name, reason);
            return new MailRejected(reason, ProviderSide: true);
        }

        var mechanisms = hello.AuthMechanisms();
        if (mechanisms.Contains("PLAIN"))
        {
            var payload = Base64($"\0{smtp.Username}\0{smtp.Password}");
            var plain = await session.CommandAsync($"AUTH PLAIN {payload}", cancellationToken);
            return plain.Code == 235 ? null : ClassifyReply("AUTH PLAIN", plain, providerSide: true);
        }

        if (!mechanisms.Contains("LOGIN"))
        {
            const string reason = "SMTP server offers neither AUTH PLAIN nor AUTH LOGIN.";
            LogProviderMisconfigured(logger, Name, reason);
            return new MailRejected(reason, ProviderSide: true);
        }

        var login = await session.CommandAsync("AUTH LOGIN", cancellationToken);
        if (login.Code != 334)
        {
            return ClassifyReply("AUTH LOGIN", login, providerSide: true);
        }

        var user = await session.CommandAsync(Base64(smtp.Username), cancellationToken);
        if (user.Code != 334)
        {
            return ClassifyReply("AUTH LOGIN username", user, providerSide: true);
        }

        var password = await session.CommandAsync(Base64(smtp.Password), cancellationToken);
        return password.Code == 235 ? null : ClassifyReply("AUTH LOGIN password", password, providerSide: true);
    }

    private async ValueTask<MailSendOutcome> TransferAsync(SmtpSession session, SmtpReply hello, OutgoingMail mail, CancellationToken cancellationToken)
    {
        var international = !MailHeaders.IsAscii(mail.To) || !MailHeaders.IsAscii(config.From);
        if (international && !hello.Advertises("SMTPUTF8"))
        {
            return new MailRejected("SMTP server does not support internationalized addresses.", ProviderSide: false);
        }

        var from = await session.CommandAsync($"MAIL FROM:<{config.From}>{(international ? " SMTPUTF8" : string.Empty)}", cancellationToken);
        if (from.Code != 250)
        {
            return ClassifyReply("MAIL FROM", from, providerSide: true);
        }

        var recipient = await session.CommandAsync($"RCPT TO:<{mail.To}>", cancellationToken);
        if (recipient.Code is not (250 or 251))
        {
            return ClassifyReply("RCPT TO", recipient, providerSide: false, mail.To);
        }

        var data = await session.CommandAsync("DATA", cancellationToken);
        if (data.Code != 354)
        {
            return ClassifyReply("DATA", data, providerSide: false, mail.To);
        }

        var accepted = await session.SendDataAsync(MailMime.Compose(mail, config, timeProvider.GetUtcNow()), cancellationToken);
        if (accepted.Code != 250)
        {
            return ClassifyReply("DATA", accepted, providerSide: false, mail.To);
        }

        await QuitQuietlyAsync(session, cancellationToken);
        return new MailSent(mail.To, Name);
    }

    private MailSendOutcome ClassifyReply(string stage, SmtpReply reply, bool providerSide, string? recipientToRedact = null)
    {
        var summary = SanitizeSummary(reply.Summary, recipientToRedact);
        if (reply.Code == 0 || reply.Code is >= 400 and < 500)
        {
            LogTransientReply(logger, Name, stage, reply.Code);
            return new MailTransientFailure($"SMTP {stage} temporary failure: {summary}");
        }

        if (reply.Code is >= 500 and < 600)
        {
            var isProviderSide = providerSide || reply.Code == 552;
            if (isProviderSide)
            {
                LogProviderRejected(logger, Name, stage, reply.Code);
            }
            else
            {
                LogMessageRejected(logger, Name, stage, reply.Code);
            }

            return new MailRejected($"SMTP {stage} rejected: {summary}", ProviderSide: isProviderSide);
        }

        LogTransientReply(logger, Name, stage, reply.Code);
        return new MailTransientFailure($"SMTP {stage} unexpected reply: {summary}");
    }

    private static string SanitizeSummary(string summary, string? recipient) =>
        recipient is { Length: > 0 }
            ? summary.Replace(recipient, "[redacted]", StringComparison.OrdinalIgnoreCase)
            : summary;

    private static async Task QuitQuietlyAsync(SmtpSession session, CancellationToken cancellationToken)
    {
        try
        {
            await session.CommandAsync("QUIT", cancellationToken);
        }
        catch (Exception exception) when (exception is SocketException or IOException or OperationCanceledException)
        {
        }
    }

    private static string Base64(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

    private static bool IsLoopbackHost(string host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address));

    [LoggerMessage(Level = LogLevel.Warning, Message = "SMTP transport '{Provider}' timed out")]
    private static partial void LogTimedOut(ILogger logger, string provider);

    [LoggerMessage(Level = LogLevel.Warning, Message = "SMTP transport '{Provider}' failed: {Reason}")]
    private static partial void LogDeliveryFailed(ILogger logger, string provider, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "SMTP transport '{Provider}' misconfigured: {Reason}")]
    private static partial void LogProviderMisconfigured(ILogger logger, string provider, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "SMTP transport '{Provider}' transient failure at {Stage} ({Code})")]
    private static partial void LogTransientReply(ILogger logger, string provider, string stage, int code);

    [LoggerMessage(Level = LogLevel.Warning, Message = "SMTP transport '{Provider}' provider rejection at {Stage} ({Code})")]
    private static partial void LogProviderRejected(ILogger logger, string provider, string stage, int code);

    [LoggerMessage(Level = LogLevel.Warning, Message = "SMTP transport '{Provider}' rejected message at {Stage} ({Code})")]
    private static partial void LogMessageRejected(ILogger logger, string provider, string stage, int code);
}
