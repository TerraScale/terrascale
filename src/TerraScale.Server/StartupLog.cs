namespace TerraScale.Server;

public static partial class StartupLog
{
    [LoggerMessage(EventId = 7001, Level = LogLevel.Warning, Message = "Optional integration disabled: {Warning}")]
    public static partial void OptionalIntegrationDisabled(ILogger logger, string warning);

    [LoggerMessage(EventId = 7002, Level = LogLevel.Information, Message = "Security posture: {Posture}")]
    public static partial void SecurityPosture(ILogger logger, string posture);

    [LoggerMessage(EventId = 7003, Level = LogLevel.Warning, Message = "Optional secret ignored: {Warning}")]
    public static partial void OptionalSecretIgnored(ILogger logger, string warning);

    [LoggerMessage(EventId = 7004, Level = LogLevel.Information, Message = "Opening platform store {DatabaseKey}: {Bytes} bytes and {WalBytes} bytes of write-ahead log to read and check")]
    public static partial void OpeningPlatformStore(ILogger logger, string databaseKey, long bytes, long walBytes);

    [LoggerMessage(EventId = 7005, Level = LogLevel.Information, Message = "Startup step {Step} took {ElapsedMs} ms")]
    public static partial void SlowStep(ILogger logger, string step, long elapsedMs);
}
