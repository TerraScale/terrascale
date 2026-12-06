namespace TerraScale.Server.Infrastructure.Mail;

public static class MailRegistration
{
    extension(IServiceCollection services)
    {
        public IServiceCollection AddTerraScaleMail()
        {
            services.AddSingleton(SmtpConfig.FromEnvironment());
            services.AddSingleton<SmtpMailer>();
            services.AddSingleton<IMailer>(static provider => provider.GetRequiredService<SmtpMailer>());
            services.AddSingleton<MailOutbox>();
            services.AddHostedService(static provider => provider.GetRequiredService<MailOutbox>());
            services.AddSingleton<AuthMailContent>();
            return services;
        }
    }

    extension(WebApplication app)
    {
        public WebApplication ReportTerraScaleMail()
        {
            var config = app.Services.GetRequiredService<SmtpConfig>();
            var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(MailRegistration).FullName ?? nameof(MailRegistration));
            MailStartupLog.Report(logger, config);
            return app;
        }
    }
}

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
