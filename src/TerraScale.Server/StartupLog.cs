namespace TerraScale.Server;

public static partial class StartupLog
{
    [LoggerMessage(EventId = 7001, Level = LogLevel.Warning, Message = "Optional integration disabled: {Warning}")]
    public static partial void OptionalIntegrationDisabled(ILogger logger, string warning);
}
