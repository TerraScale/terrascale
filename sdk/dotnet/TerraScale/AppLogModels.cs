namespace TerraScale;

public enum AppLogKind
{
    Request,
    Guest,
}

public enum AppLogLevel
{
    Debug,
    Info,
    Warn,
    Error,
}

public sealed record AppLogFilter
{
    public string? TenantId { get; init; }

    public int? Limit { get; init; }

    public string? Cursor { get; init; }

    public AppLogLevel? Level { get; init; }

    public AppLogKind? Kind { get; init; }
}

public sealed record AppRequestLogEntry(
    string Node,
    long Sequence,
    DateTimeOffset At,
    string Version,
    string Method,
    string Path,
    int Status,
    int DurationMs,
    string Trigger,
    string? ErrorCode,
    string? TenantId = null);

public sealed record AppGuestLogEntry(
    string Node,
    long Sequence,
    DateTimeOffset At,
    string Version,
    string Level,
    string Message,
    IReadOnlyDictionary<string, string>? Fields,
    string InvocationId,
    string? TenantId = null);

public readonly union AppLogItem(AppRequestLogEntry, AppGuestLogEntry);

public sealed record AppLogUnavailableServer(string Node, string Region, string Reason);

public sealed record AppLogsResponse(
    IReadOnlyList<AppLogItem> Items,
    string? NextCursor,
    bool HasMore,
    bool Gap,
    long Missed,
    IReadOnlyList<string> Servers,
    IReadOnlyList<AppLogUnavailableServer> UnavailableServers);

public sealed record AppLogServersEvent(
    IReadOnlyList<string> Servers,
    IReadOnlyList<AppLogUnavailableServer> UnavailableServers);

public sealed record AppLogGapEvent(string Node, long Missed);

public readonly union AppLogStreamEvent(AppLogServersEvent, AppLogItem, AppLogGapEvent, ApiFailure);

public readonly union AppLogsOutcome(AppLogsResponse, ApiFailure) : ISdkOutcome<AppLogsOutcome>
{
    static AppLogsOutcome ISdkOutcome<AppLogsOutcome>.FromFailure(ApiFailure failure) => failure;
}

internal sealed record AppLogItemWire(
    string? Kind,
    string? Node,
    long Sequence,
    DateTimeOffset At,
    string? Version,
    string? Method = null,
    string? Path = null,
    int? Status = null,
    int? DurationMs = null,
    string? Trigger = null,
    string? ErrorCode = null,
    string? Level = null,
    string? Message = null,
    IReadOnlyDictionary<string, string>? Fields = null,
    string? InvocationId = null,
    string? TenantId = null);

internal sealed record AppLogsWireResponse(
    IReadOnlyList<AppLogItemWire> Items,
    string? NextCursor,
    bool HasMore,
    bool Gap,
    long Missed,
    IReadOnlyList<string> Servers,
    IReadOnlyList<AppLogUnavailableServer> UnavailableServers);

internal readonly union AppLogsWireOutcome(AppLogsWireResponse, ApiFailure) : ISdkOutcome<AppLogsWireOutcome>
{
    static AppLogsWireOutcome ISdkOutcome<AppLogsWireOutcome>.FromFailure(ApiFailure failure) => failure;
}
