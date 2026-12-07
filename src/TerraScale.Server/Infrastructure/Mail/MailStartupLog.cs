namespace TerraScale.Server.Infrastructure.Mail;

public static partial class MailStartupLog
{
    public static void Report(ILogger logger, MailConfig config, IReadOnlyList<IMailTransport> activeProviders)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(activeProviders);

        if (activeProviders.Count == 0)
        {
            LogDisabled(logger);
            return;
        }

        if (activeProviders.Count == 1)
        {
            var provider = activeProviders[0];
            if (provider.Name == "capture")
            {
                LogCapture(logger);
            }
            else
            {
                LogSingleProvider(logger, provider.Name);
            }

            return;
        }

        var strategy = config.Strategy == MailRoutingStrategy.RoundRobin ? "round_robin" : "failover";
        var providers = string.Join(", ", activeProviders.Select(static provider => provider.Name));
        LogRouter(logger, strategy, providers);
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Transactional email is disabled; configure Cloudflare Email Service, SMTP/OCI, or TS_SMTP_CAPTURE_DIR")]
    private static partial void LogDisabled(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Transactional email is captured to disk instead of sent")]
    private static partial void LogCapture(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Transactional email via {Provider}")]
    private static partial void LogSingleProvider(ILogger logger, string provider);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Transactional email router active ({Strategy}) across providers: {Providers}")]
    private static partial void LogRouter(ILogger logger, string strategy, string providers);
}
