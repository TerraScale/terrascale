namespace TerraScale.Server.Infrastructure.Mail;

internal static partial class MailStartupLog
{
    public static void Report(ILogger logger, SmtpConfig config)
    {
        if (config.SmtpEnabled)
        {
            LogSmtp(logger, config.Host, config.Port, config.ImplicitTls ? "implicit-tls" : config.StartTls ? "starttls" : "plaintext");
        }
        else if (config.CaptureEnabled)
        {
            LogCapture(logger);
        }
        else
        {
            LogDisabled(logger);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Transactional email via SMTP {Host}:{Port} ({Security})")]
    private static partial void LogSmtp(ILogger logger, string host, int port, string security);

    [LoggerMessage(Level = LogLevel.Information, Message = "Transactional email is captured to TS_SMTP_CAPTURE_DIR instead of sent")]
    private static partial void LogCapture(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Transactional email is disabled; set TS_SMTP_HOST to send verification and password reset emails")]
    private static partial void LogDisabled(ILogger logger);
}
