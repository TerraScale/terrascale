using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;

namespace TerraScale.Server.Infrastructure.Mail;

public sealed partial class SmtpMailer(SmtpConfig config, TimeProvider timeProvider, ILogger<SmtpMailer> logger) : IMailer
{
    public static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(10);

    public bool IsConfigured => config.IsConfigured;

    public async ValueTask<MailSendOutcome> SendAsync(OutgoingMail mail, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(mail);
        if (MailHeaders.ValidateAddress(mail.To) is { } addressProblem)
        {
            return new MailRejected($"Recipient {addressProblem}.");
        }

        if (MailHeaders.ValidateText(mail.Subject) is { } subjectProblem)
        {
            return new MailRejected($"Subject {subjectProblem}.");
        }

        if (config.SmtpEnabled)
        {
            return await DeliverAsync(mail, cancellationToken);
        }

        if (config.CaptureEnabled && config.CaptureDirectory is { } directory)
        {
            return await CaptureAsync(mail, directory, cancellationToken);
        }

        LogDisabled(logger);
        return new MailDisabled("Email delivery is not configured. Set TS_SMTP_HOST or TS_SMTP_CAPTURE_DIR.");
    }

    private async ValueTask<MailSendOutcome> CaptureAsync(OutgoingMail mail, string directory, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var name = $"{now.UtcTicks:D20}-{Guid.CreateVersion7(now):N}";
        try
        {
            Directory.CreateDirectory(directory);
            var temporary = Path.Combine(directory, $".{name}.tmp");
            var final = Path.Combine(directory, $"{name}.json");
            await File.WriteAllBytesAsync(
                temporary,
                JsonSerializer.SerializeToUtf8Bytes(new CapturedMail(mail.To, mail.Subject, mail.Text, mail.Html, now), ServerJson.Options),
                cancellationToken);
            File.Move(temporary, final, overwrite: false);
            return new MailSent(mail.To);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogCaptureFailed(logger, exception.Message);
            return new MailFailed($"Could not write captured email: {exception.Message}");
        }
    }

    private async ValueTask<MailSendOutcome> DeliverAsync(OutgoingMail mail, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(StepTimeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            await using var session = await SmtpSession.ConnectAsync(config.Host, config.Port, config.ImplicitTls, timeout, StepTimeout, linked.Token);
            var outcome = await ConverseAsync(session, mail, linked.Token);
            if (outcome is MailFailed failed)
            {
                LogDeliveryFailed(logger, failed.Reason);
            }

            return outcome;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            LogDeliveryFailed(logger, "SMTP server timed out.");
            return new MailFailed("SMTP server timed out.");
        }
        catch (Exception exception) when (exception is SocketException or IOException or AuthenticationException)
        {
            LogDeliveryFailed(logger, exception.Message);
            return new MailFailed($"SMTP delivery failed: {exception.Message}");
        }
    }

    private async ValueTask<MailSendOutcome> ConverseAsync(SmtpSession session, OutgoingMail mail, CancellationToken cancellationToken)
    {
        var greeting = await session.ReadReplyAsync(cancellationToken);
        if (greeting.Code != 220)
        {
            return Unexpected("greeting", greeting);
        }

        var hello = await session.CommandAsync($"EHLO {MailHeaders.DomainOf(config.From)}", cancellationToken);
        if (hello.Code != 250)
        {
            return Unexpected("EHLO", hello);
        }

        if (!session.IsEncrypted && config.StartTls)
        {
            if (!hello.Advertises("STARTTLS"))
            {
                return new MailFailed("SMTP server does not offer STARTTLS; set TS_SMTP_STARTTLS=false only for trusted local relays.");
            }

            var started = await session.CommandAsync("STARTTLS", cancellationToken);
            if (started.Code != 220)
            {
                return Unexpected("STARTTLS", started);
            }

            await session.UpgradeAsync(cancellationToken);
            hello = await session.CommandAsync($"EHLO {MailHeaders.DomainOf(config.From)}", cancellationToken);
            if (hello.Code != 250)
            {
                return Unexpected("EHLO", hello);
            }
        }

        if (config.Username.Length > 0 && await AuthenticateAsync(session, hello, cancellationToken) is { } authFailure)
        {
            return authFailure;
        }

        return await TransferAsync(session, hello, mail, cancellationToken);
    }

    private async ValueTask<MailSendOutcome?> AuthenticateAsync(SmtpSession session, SmtpReply hello, CancellationToken cancellationToken)
    {
        if (!session.IsEncrypted && !IsLoopbackHost(config.Host))
        {
            return new MailFailed("Refusing to send SMTP credentials over an unencrypted connection.");
        }

        var mechanisms = hello.AuthMechanisms();
        if (mechanisms.Contains("PLAIN"))
        {
            var payload = Base64($"\0{config.Username}\0{config.Password}");
            var plain = await session.CommandAsync($"AUTH PLAIN {payload}", cancellationToken);
            return plain.Code == 235 ? null : Unexpected("AUTH PLAIN", plain);
        }

        if (!mechanisms.Contains("LOGIN"))
        {
            return new MailFailed("SMTP server offers neither AUTH PLAIN nor AUTH LOGIN.");
        }

        var login = await session.CommandAsync("AUTH LOGIN", cancellationToken);
        if (login.Code != 334)
        {
            return Unexpected("AUTH LOGIN", login);
        }

        var user = await session.CommandAsync(Base64(config.Username), cancellationToken);
        if (user.Code != 334)
        {
            return Unexpected("AUTH LOGIN username", user);
        }

        var password = await session.CommandAsync(Base64(config.Password), cancellationToken);
        return password.Code == 235 ? null : Unexpected("AUTH LOGIN password", password);
    }

    private async ValueTask<MailSendOutcome> TransferAsync(SmtpSession session, SmtpReply hello, OutgoingMail mail, CancellationToken cancellationToken)
    {
        var international = !MailHeaders.IsAscii(mail.To) || !MailHeaders.IsAscii(config.From);
        if (international && !hello.Advertises("SMTPUTF8"))
        {
            return new MailRejected("SMTP server does not support internationalized addresses.");
        }

        var from = await session.CommandAsync($"MAIL FROM:<{config.From}>{(international ? " SMTPUTF8" : string.Empty)}", cancellationToken);
        if (from.Code != 250)
        {
            return Unexpected("MAIL FROM", from);
        }

        var recipient = await session.CommandAsync($"RCPT TO:<{mail.To}>", cancellationToken);
        if (recipient.Code is not (250 or 251))
        {
            return recipient.Code is >= 500 and < 600
                ? new MailRejected($"Recipient refused: {recipient.Summary}")
                : Unexpected("RCPT TO", recipient);
        }

        var data = await session.CommandAsync("DATA", cancellationToken);
        if (data.Code != 354)
        {
            return Unexpected("DATA", data);
        }

        var accepted = await session.SendDataAsync(MailMime.Compose(mail, config, timeProvider.GetUtcNow()), cancellationToken);
        if (accepted.Code != 250)
        {
            return Unexpected("message", accepted);
        }

        await QuitQuietlyAsync(session, cancellationToken);
        return new MailSent(mail.To);
    }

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

    private static MailFailed Unexpected(string stage, SmtpReply reply) => new($"SMTP {stage} failed: {reply.Summary}");

    private static string Base64(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

    private static bool IsLoopbackHost(string host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address));

    [LoggerMessage(Level = LogLevel.Warning, Message = "Email delivery is disabled; set TS_SMTP_HOST or TS_SMTP_CAPTURE_DIR to send transactional email")]
    private static partial void LogDisabled(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "SMTP delivery failed: {Reason}")]
    private static partial void LogDeliveryFailed(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Email capture failed: {Reason}")]
    private static partial void LogCaptureFailed(ILogger logger, string reason);
}
