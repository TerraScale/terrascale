using System.Globalization;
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

        if (!HasValidDomainLabels(mail.To))
        {
            return new MailRejected("Recipient domain is invalid.", ProviderSide: false);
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
        using var overallTimeout = new CancellationTokenSource(OverallBudget(config.StepTimeout), timeProvider);
        using var stepTimeout = new CancellationTokenSource(config.StepTimeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, overallTimeout.Token, stepTimeout.Token);
        SmtpSession? session = null;
        try
        {
            session = await SmtpSession.ConnectAsync(
                smtp.Host,
                smtp.Port,
                smtp.ImplicitTls,
                stepTimeout,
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
            var reason = exception switch
            {
                SocketException socket => $"smtp socket {socket.SocketErrorCode}",
                AuthenticationException => "smtp tls handshake failed",
                _ => "smtp connection lost",
            };
            LogDeliveryFailed(logger, Name, reason);
            return new MailTransientFailure(reason);
        }
        finally
        {
            if (session is not null)
            {
                await DisposeQuietlyAsync(session);
            }
        }
    }

    private async ValueTask<MailSendOutcome> ConverseAsync(SmtpSession session, OutgoingMail mail, CancellationToken cancellationToken)
    {
        var greeting = await session.ReadReplyAsync(cancellationToken);
        if (greeting.Code != 220)
        {
            return ClassifyReply("greeting", greeting, providerSide: true);
        }

        var ehloDomain = EhloDomain(config.From);
        var hello = await session.CommandAsync($"EHLO {ehloDomain}", cancellationToken);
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
            hello = await session.CommandAsync($"EHLO {ehloDomain}", cancellationToken);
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
        if (!session.IsEncrypted && !MailHeaders.IsLoopbackHost(smtp.Host))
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
            const string reason = "SMTP server does not advertise SMTPUTF8 for an internationalized address.";
            LogProviderMisconfigured(logger, Name, reason);
            return new MailRejected(reason, ProviderSide: true);
        }

        var from = await session.CommandAsync($"MAIL FROM:<{config.From}>{(international ? " SMTPUTF8" : string.Empty)}", cancellationToken);
        if (from.Code != 250)
        {
            return ClassifyReply("MAIL FROM", from, providerSide: true);
        }

        var recipient = await session.CommandAsync($"RCPT TO:<{mail.To}>", cancellationToken);
        if (recipient.Code is not (250 or 251))
        {
            return ClassifyReply("RCPT TO", recipient, providerSide: false);
        }

        var data = await session.CommandAsync("DATA", cancellationToken);
        if (data.Code != 354)
        {
            return ClassifyReply("DATA", data, providerSide: false, dataStage: true);
        }

        SmtpReply accepted;
        try
        {
            accepted = await session.SendDataAsync(MailMime.Compose(mail, config, timeProvider.GetUtcNow()), cancellationToken);
        }
        catch (Exception failure) when (failure is SocketException or IOException or AuthenticationException or OperationCanceledException)
        {
            return new MailAcceptanceUnconfirmed("The SMTP session ended during message submission.");
        }
        if (accepted.Code != 250 && accepted.Code is < 400 or >= 600)
        {
            return new MailAcceptanceUnconfirmed("The SMTP server did not confirm message submission.");
        }
        if (accepted.Code != 250)
        {
            return ClassifyReply("DATA", accepted, providerSide: false, dataStage: true);
        }

        await QuitQuietlyAsync(session, cancellationToken);
        return new MailSent(mail.To, Name);
    }

    private MailSendOutcome ClassifyReply(
        string stage,
        SmtpReply reply,
        bool providerSide,
        bool dataStage = false)
    {
        var summary = Describe(stage, reply);
        if (reply.Code == 0 || reply.Code is >= 400 and < 500)
        {
            LogTransientReply(logger, Name, stage, reply.Code);
            return new MailTransientFailure(summary);
        }

        if (reply.Code is >= 500 and < 600)
        {
            var isProviderSide = providerSide || (dataStage && reply.Code == 552);
            if (isProviderSide)
            {
                LogProviderRejected(logger, Name, stage, reply.Code);
            }
            else
            {
                LogMessageRejected(logger, Name, stage, reply.Code);
            }

            return new MailRejected(summary, ProviderSide: isProviderSide);
        }

        LogTransientReply(logger, Name, stage, reply.Code);
        return new MailTransientFailure(summary);
    }

    private static async Task QuitQuietlyAsync(SmtpSession session, CancellationToken cancellationToken)
    {
        try
        {
            await session.CommandAsync("QUIT", cancellationToken);
        }
        catch (Exception exception) when (exception is SocketException or IOException or AuthenticationException or ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    private static async ValueTask DisposeQuietlyAsync(SmtpSession session)
    {
        try
        {
            await session.DisposeAsync();
        }
        catch (Exception exception) when (exception is SocketException or IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    private static TimeSpan OverallBudget(TimeSpan stepTimeout)
    {
        var triple = stepTimeout.Ticks * 3;
        var bounded = (stepTimeout.Ticks * 2) + TimeSpan.FromSeconds(15).Ticks;
        return TimeSpan.FromTicks(Math.Min(triple, bounded));
    }

    private static string EhloDomain(string address)
    {
        var domain = MailHeaders.DomainOf(address);
        if (MailHeaders.IsAscii(domain))
        {
            return domain;
        }

        try
        {
            return new IdnMapping().GetAscii(domain);
        }
        catch (Exception exception) when (exception is ArgumentException or PlatformNotSupportedException)
        {
            return "localhost";
        }
    }

    private static bool HasValidDomainLabels(string address)
    {
        var at = address.LastIndexOf('@');
        if (at <= 0 || at >= address.Length - 1)
        {
            return false;
        }

        var domain = address.AsSpan(at + 1);
        return !domain.StartsWith('.') && !domain.EndsWith('.') && !domain.Contains("..", StringComparison.Ordinal);
    }

    private static string Describe(string stage, SmtpReply reply)
    {
        if (reply.Code == 0)
        {
            return $"smtp {stage} no valid reply";
        }

        var code = reply.Code.ToString(CultureInfo.InvariantCulture);
        return EnhancedStatus(reply) is { } enhanced ? $"smtp {stage} {code} {enhanced}" : $"smtp {stage} {code}";
    }

    private static string? EnhancedStatus(SmtpReply reply)
    {
        if (reply.Lines.Count == 0)
        {
            return null;
        }

        var line = reply.Lines[0];
        var end = line.IndexOf(' ', StringComparison.Ordinal);
        var candidate = end < 0 ? line : line[..end];
        var parts = candidate.Split('.');
        return parts.Length == 3
            && parts[0] is "2" or "4" or "5"
            && parts[1] is { Length: >= 1 and <= 3 } && parts[1].All(char.IsAsciiDigit)
            && parts[2] is { Length: >= 1 and <= 3 } && parts[2].All(char.IsAsciiDigit)
                ? candidate
                : null;
    }

    private static string Base64(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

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
