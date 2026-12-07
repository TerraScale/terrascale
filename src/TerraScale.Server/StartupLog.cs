namespace TerraScale.Server;

public static partial class StartupLog
{
    [LoggerMessage(EventId = 7001, Level = LogLevel.Warning, Message = "Optional integration disabled: {Warning}")]
    public static partial void OptionalIntegrationDisabled(ILogger logger, string warning);

    [LoggerMessage(EventId = 7002, Level = LogLevel.Information, Message = "Security posture: {Posture}")]
    public static partial void SecurityPosture(ILogger logger, string posture);

    [LoggerMessage(EventId = 7003, Level = LogLevel.Warning, Message = "Optional secret ignored: {Warning}")]
    public static partial void OptionalSecretIgnored(ILogger logger, string warning);
}
