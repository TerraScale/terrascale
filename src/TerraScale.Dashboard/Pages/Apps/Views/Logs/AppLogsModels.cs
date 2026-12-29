using System.Globalization;
using System.Text.Json;
using TerraScale.Dashboard.Pages.Apps.Models;
using TerraScale.Dashboard.Pages.Apps.Views.Traffic;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Apps.Views.Logs;

public static class AppLogsRoutes
{
    public const string LevelQuery = "level";
    public const string KindQuery = "kind";
    public const string CursorQuery = "cursor";
    public const string RequestQuery = "request";
    public const string StreamPath = "/app/_/apps/logs/stream";
    public const int DefaultLimit = 200;
    public const int MaxLoadedLines = 10_000;

    public static IReadOnlyList<(string Value, string Label)> Levels { get; } =
    [
        ("", "All levels"),
        ("debug", "Debug"),
        ("info", "Info"),
        ("warn", "Warn"),
        ("error", "Error"),
    ];

    public static IReadOnlyList<(string Value, string Label)> Kinds { get; } =
    [
        ("", "All kinds"),
        ("request", "Requests"),
        ("guest", "App output"),
    ];

    public static AppLogLevel? ParseLevel(string? value) => value?.ToLowerInvariant() switch
    {
        "debug" => AppLogLevel.Debug,
        "info" => AppLogLevel.Info,
        "warn" => AppLogLevel.Warn,
        "error" => AppLogLevel.Error,
        _ => null,
    };

    public static string? LevelKey(AppLogLevel? level) => level switch
    {
        AppLogLevel.Debug => "debug",
        AppLogLevel.Info => "info",
        AppLogLevel.Warn => "warn",
        AppLogLevel.Error => "error",
        null => null,
        _ => null,
    };

    public static AppLogKind? ParseKind(string? value) => value?.ToLowerInvariant() switch
    {
        "request" => AppLogKind.Request,
        "guest" => AppLogKind.Guest,
        _ => null,
    };

    public static string? KindKey(AppLogKind? kind) => kind switch
    {
        AppLogKind.Request => "request",
        AppLogKind.Guest => "guest",
        null => null,
        _ => null,
    };

    public static string StreamUrl(string projectId, string app, AppLogLevel? level, AppLogKind? kind, string? tenantId) =>
        AppDisplayFormat.AppendQuery(
            StreamPath,
            (DashboardTabScopes.ProjectQuery, projectId),
            (AppsRoutes.AppQuery, app),
            (LevelQuery, LevelKey(level)),
            (KindQuery, KindKey(kind)),
            ("tenantId", tenantId));
}

public sealed record AppLogRow(
    string Id,
    string Kind,
    string Node,
    long Sequence,
    DateTimeOffset At,
    string Version,
    string Level,
    string Summary,
    string? ErrorCode,
    string? InvocationId,
    string? Method,
    string? Path,
    int? Status,
    int? DurationMs,
    string? Trigger,
    IReadOnlyDictionary<string, string>? Fields)
{
    public string Tone => Level switch
    {
        "error" => DashboardTones.Danger,
        "warn" => DashboardTones.Warn,
        "info" => DashboardTones.Info,
        _ => DashboardTones.Muted,
    };

    public string LevelLabel => Level switch
    {
        "error" => "ERROR",
        "warn" => "WARN",
        "info" => "INFO",
        _ => "DEBUG",
    };

    public string CopyLine() =>
        Kind == "request"
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"{AppDisplayFormat.Exact(At)} [{Node}] {LevelLabel} {Method} {Path} -> {Status} ({DurationMs} ms) trigger={Trigger}{(ErrorCode is { Length: > 0 } err ? $" error={err}" : string.Empty)} version={Version}")
            : $"{AppDisplayFormat.Exact(At)} [{Node}] {LevelLabel} {Summary}{(InvocationId is { Length: > 0 } inv ? $" inv={inv}" : string.Empty)} version={Version}";

    public string? FieldsJson() =>
        Fields is { Count: > 0 } ? JsonSerializer.Serialize(Fields, FieldJsonOptions) : null;

    private static readonly JsonSerializerOptions FieldJsonOptions = new()
    {
        WriteIndented = true,
    };

    public static AppLogRow FromItem(AppLogItem item) => item switch
    {
        AppRequestLogEntry req => new(
            Id: string.Create(CultureInfo.InvariantCulture, $"{req.Node}:{req.Sequence}"),
            Kind: "request",
            Node: req.Node,
            Sequence: req.Sequence,
            At: req.At,
            Version: req.Version,
            Level: req.Status >= 500 ? "error" : req.Status >= 400 ? "warn" : "info",
            Summary: string.Create(CultureInfo.InvariantCulture, $"{req.Method} {req.Path} {req.Status} ({req.DurationMs} ms)"),
            ErrorCode: req.ErrorCode,
            InvocationId: null,
            Method: req.Method,
            Path: req.Path,
            Status: req.Status,
            DurationMs: req.DurationMs,
            Trigger: req.Trigger,
            Fields: null),
        AppGuestLogEntry guest => new(
            Id: string.Create(CultureInfo.InvariantCulture, $"{guest.Node}:{guest.Sequence}"),
            Kind: "guest",
            Node: guest.Node,
            Sequence: guest.Sequence,
            At: guest.At,
            Version: guest.Version,
            Level: NormalizeLevel(guest.Level),
            Summary: guest.Message,
            ErrorCode: null,
            InvocationId: guest.InvocationId,
            Method: null,
            Path: null,
            Status: null,
            DurationMs: null,
            Trigger: null,
            Fields: guest.Fields),
    };

    private static string NormalizeLevel(string? level) => level?.ToLowerInvariant() switch
    {
        "error" => "error",
        "warn" or "warning" => "warn",
        "info" => "info",
        _ => "debug",
    };
}

public sealed record AppLogsModel(
    string ProjectId,
    string AppName,
    string PageUrl,
    bool CanManage,
    DateTimeOffset Now,
    AppLogLevel? Level,
    AppLogKind? Kind,
    string? Cursor,
    string? SelectedRequestId,
    IReadOnlyList<AppLogRow> Items,
    string? NextCursor,
    bool HasMore,
    bool Gap,
    long Missed,
    IReadOnlyList<string> Servers,
    IReadOnlyList<AppLogUnavailableServer> UnavailableServers,
    DashboardError? Error = null)
{
    public AppTenantFilter? Tenant { get; init; }

    public string FilterUrl(AppLogLevel? level, AppLogKind? kind, string? cursor = null, string? requestId = null) =>
        AppsRoutes.AppUrl(
            ProjectId,
            AppName,
            AppSection.Logs,
            ("tenantId", Tenant?.Id),
            (AppLogsRoutes.LevelQuery, AppLogsRoutes.LevelKey(level)),
            (AppLogsRoutes.KindQuery, AppLogsRoutes.KindKey(kind)),
            (AppLogsRoutes.CursorQuery, cursor),
            (AppLogsRoutes.RequestQuery, requestId));

    public string RetryUrl => FilterUrl(Level, Kind, Cursor, SelectedRequestId);

    public string StreamUrl => AppLogsRoutes.StreamUrl(ProjectId, AppName, Level, Kind, Tenant?.Id);

    public AppLogRow? SelectedRow => SelectedRequestId is { Length: > 0 } id
        ? Items.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.Ordinal)
            || string.Equals(r.InvocationId, id, StringComparison.Ordinal))
        : null;

    public string AllVisibleText() => string.Join('\n', Items.Select(static r => r.CopyLine()));
}
