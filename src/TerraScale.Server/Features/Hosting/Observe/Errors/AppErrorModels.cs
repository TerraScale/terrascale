using System.Globalization;
using System.Security.Cryptography;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Observe.Errors;

internal sealed record AppErrorConfig(
    string DatabasePath,
    string Node,
    string Region,
    byte[] UserHashKey,
    TimeSpan FlushInterval,
    TimeSpan Retention,
    TimeSpan MinuteRetention,
    TimeSpan PruneInterval,
    TimeSpan AlertInterval,
    int MaxEventsPerIssue,
    int MaxEventsPerApp,
    long MaxBytesPerApp,
    long MaxTotalBytes,
    int MaxIssuesPerApp,
    int MaxInflightIssues,
    int SampleQueueCapacity,
    int InitialSamplesPerIssue,
    int SampleBurstPerWindow,
    TimeSpan SampleWindow)
{
    public const string DatabaseFileName = "_app_errors.db";
    public const string DistinctPrecisionDescription = "exact up to 32; HyperLogLog p=8 (~6.5% RSE) above 32";
    public const int DefaultFlushIntervalSeconds = 5;
    public const int DefaultRetentionDays = 30;
    public const int DefaultMinuteRetentionHours = 24;
    public const int DefaultPruneIntervalMinutes = 60;
    public const int DefaultAlertIntervalSeconds = 30;
    public const int DefaultMaxEventsPerIssue = 50;
    public const int DefaultMaxEventsPerApp = 2_000;
    public const long DefaultMaxBytesPerApp = 16L * 1024 * 1024;
    public const long DefaultMaxTotalBytes = 256L * 1024 * 1024;
    public const int DefaultMaxIssuesPerApp = 2_000;
    public const int DefaultMaxInflightIssues = 8_192;
    public const int DefaultSampleQueueCapacity = 4_096;
    public const int DefaultInitialSamplesPerIssue = 5;
    public const int DefaultSampleBurstPerWindow = 5;
    public const int DefaultSampleWindowSeconds = 60;
    public static readonly TimeSpan PeerTimeout = TimeSpan.FromSeconds(2);

    public static AppErrorConfig FromEnvironment(ServerConfig server)
    {
        ArgumentNullException.ThrowIfNull(server);
        var flushSeconds = ReadInt("TS_APP_ERRORS_FLUSH_INTERVAL_SECONDS", DefaultFlushIntervalSeconds, 1, 300);
        var alertSeconds = ReadInt("TS_APP_ERRORS_ALERT_INTERVAL_SECONDS", DefaultAlertIntervalSeconds, 5, 600);
        var maxEventsPerIssue = ReadInt("TS_APP_ERRORS_MAX_EVENTS_PER_ISSUE", DefaultMaxEventsPerIssue, 5, 500);
        var maxEventsPerApp = ReadInt("TS_APP_ERRORS_MAX_EVENTS_PER_APP", DefaultMaxEventsPerApp, 50, 50_000);
        var userHashKey = HMACSHA256.HashData(server.MasterKey, "terrascale:app-errors-user:v1"u8);
        return new AppErrorConfig(
            Path.Combine(server.DataDirectory, DatabaseFileName),
            server.Node,
            server.Region,
            userHashKey,
            TimeSpan.FromSeconds(flushSeconds),
            TimeSpan.FromDays(DefaultRetentionDays),
            TimeSpan.FromHours(DefaultMinuteRetentionHours),
            TimeSpan.FromMinutes(DefaultPruneIntervalMinutes),
            TimeSpan.FromSeconds(alertSeconds),
            maxEventsPerIssue,
            maxEventsPerApp,
            DefaultMaxBytesPerApp,
            DefaultMaxTotalBytes,
            DefaultMaxIssuesPerApp,
            DefaultMaxInflightIssues,
            DefaultSampleQueueCapacity,
            DefaultInitialSamplesPerIssue,
            DefaultSampleBurstPerWindow,
            TimeSpan.FromSeconds(DefaultSampleWindowSeconds));
    }

    private static int ReadInt(string name, int fallback, int min, int max)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        return !string.IsNullOrWhiteSpace(raw)
            && int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Clamp(parsed, min, max)
            : fallback;
    }
}

internal enum ErrorSource : byte
{
    Auto = 0,
    Telemetry = 1,
    Browser = 2,
}

internal enum ErrorLevel : byte
{
    Error = 0,
    Warning = 1,
}

internal static class ErrorIssueStatuses
{
    public const string Open = "open";
    public const string Resolved = "resolved";
    public const string Ignored = "ignored";

    public static bool IsValid(string? value) =>
        string.Equals(value, Open, StringComparison.Ordinal)
        || string.Equals(value, Resolved, StringComparison.Ordinal)
        || string.Equals(value, Ignored, StringComparison.Ordinal);
}

internal static class ErrorAlertKinds
{
    public const string NewIssue = "error_new_issue";
    public const string Regression = "error_regression";
    public const string Spike = "error_spike";
}

internal static class ErrorLabels
{
    public static string Source(ErrorSource source) => source switch
    {
        ErrorSource.Auto => "auto",
        ErrorSource.Telemetry => "telemetry",
        ErrorSource.Browser => "browser",
        _ => "auto",
    };

    public static ErrorSource ParseSource(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "telemetry" => ErrorSource.Telemetry,
        "browser" => ErrorSource.Browser,
        _ => ErrorSource.Auto,
    };

    public static string Level(ErrorLevel level) => level switch
    {
        ErrorLevel.Warning => "warn",
        _ => "error",
    };

    public static ErrorLevel ParseLevel(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "warn" or "warning" => ErrorLevel.Warning,
        _ => ErrorLevel.Error,
    };

    public static string Trigger(AppTrigger trigger) => trigger switch
    {
        AppTrigger.Http => "http",
        AppTrigger.Upload => "upload",
        AppTrigger.Live => "live",
        AppTrigger.Proxy => "proxy",
        AppTrigger.Socket => "socket",
        AppTrigger.Cron => "cron",
        AppTrigger.Queue => "queue",
        AppTrigger.Job => "job",
        AppTrigger.Payment => "payment",
        AppTrigger.Preflight => "preflight",
        AppTrigger.AppCall => "app_call",
        AppTrigger.Describe => "describe",
        _ => "http",
    };
}

internal sealed record ErrorBreadcrumbLog(
    DateTimeOffset Timestamp,
    string Level,
    string Message,
    IReadOnlyDictionary<string, string>? Fields = null);

internal sealed record ErrorHostCall(
    string Service,
    string Operation,
    long StartMicroseconds,
    long DurationMicroseconds,
    string Outcome);

internal sealed record ErrorSourceContext(
    int StartLine,
    IReadOnlyList<string> Lines,
    int HighlightIndex);

internal sealed record ErrorStackFrame(
    string Function,
    string File,
    int? Line,
    int? Column,
    bool InApp,
    string? Module,
    string Language,
    string? Address,
    string Raw,
    bool Inlined = false,
    bool Symbolicated = false,
    ErrorSourceContext? Context = null,
    string? Hint = null);

internal sealed record ErrorCapture(
    AppKey Key,
    string Version,
    AppTrigger Trigger,
    string Type,
    string Message,
    string? Stack = null,
    ErrorSource Source = ErrorSource.Auto,
    ErrorLevel Level = ErrorLevel.Error,
    string? Method = null,
    string? RoutePath = null,
    int? Status = null,
    string? ErrorCode = null,
    string? TenantId = null,
    string? UserId = null,
    string? RequestId = null,
    string? TraceId = null,
    string? InvocationId = null,
    IReadOnlyList<string>? Fingerprint = null,
    IReadOnlyDictionary<string, string>? Tags = null,
    IReadOnlyDictionary<string, string>? Extra = null,
    IReadOnlyList<ErrorBreadcrumbLog>? Logs = null,
    IReadOnlyList<ErrorHostCall>? HostCalls = null,
    AppTrace? Trace = null,
    bool ErrorsEnabled = true,
    DateTimeOffset? OccurredAt = null);

internal readonly record struct ErrorCaptureReceipt(
    string EventId,
    string Fingerprint,
    bool Accepted,
    bool Sampled)
{
    public static readonly ErrorCaptureReceipt Skipped = new(string.Empty, string.Empty, false, false);
}

internal interface IAppErrorSymbolicator
{
    IReadOnlyList<ErrorStackFrame> Symbolicate(AppKey key, string version, IReadOnlyList<ErrorStackFrame> frames);
}

internal sealed record ErrorIgnoreRule(
    DateTimeOffset? UntilTime = null,
    long? UntilCount = null,
    bool UntilNextRelease = false)
{
    public string? Validate()
    {
        if (UntilCount is <= 0 or > 1_000_000_000)
        {
            return "ignoreRule.untilCount must be between 1 and 1000000000.";
        }

        return null;
    }
}

internal sealed record AppErrorIssueNote(
    string Id,
    string Author,
    string Body,
    DateTimeOffset CreatedAt);

internal sealed record AppErrorIssueRecord(
    string ProjectId,
    string App,
    string Fingerprint,
    string Status,
    string Type,
    string Title,
    string Culprit,
    string Level,
    string Source,
    string? Assignee,
    DateTimeOffset FirstSeen,
    DateTimeOffset LastSeen,
    string FirstRelease,
    string LastRelease,
    IReadOnlyList<string> Releases,
    string? ResolvedInRelease,
    DateTimeOffset? ResolvedAt,
    DateTimeOffset? ResolvedReleaseCreatedAt,
    int RegressionCount,
    DateTimeOffset? LastRegressedAt,
    string? LastRegressedInRelease,
    ErrorIgnoreRule? IgnoreRule,
    long? IgnoreBaseCount,
    IReadOnlyList<AppErrorIssueNote> Notes,
    bool AlertNewNotified,
    int AlertRegressionNotified,
    DateTimeOffset UpdatedAt,
    string UpdatedBy,
    string? SymbolFingerprint = null);

internal sealed record AppErrorTrendPoint(DateTimeOffset BucketStart, long Count);

internal sealed record AppErrorIssueSummary(
    string IssueId,
    string Fingerprint,
    string Status,
    string Type,
    string Title,
    string Culprit,
    string Level,
    string Source,
    string? Assignee,
    DateTimeOffset FirstSeen,
    DateTimeOffset LastSeen,
    string FirstRelease,
    string LastRelease,
    IReadOnlyList<string> Releases,
    long Count,
    long DroppedCount,
    long AffectedUsers,
    long AffectedTenants,
    string? ResolvedInRelease,
    DateTimeOffset? ResolvedAt,
    int RegressionCount,
    DateTimeOffset? LastRegressedAt,
    string? LastRegressedInRelease,
    ErrorIgnoreRule? IgnoreRule,
    int NoteCount,
    IReadOnlyList<AppErrorTrendPoint> Trend,
    DateTimeOffset UpdatedAt,
    string UpdatedBy,
    string? SymbolFingerprint = null);

internal sealed record AppErrorEventDetail(
    string EventId,
    string IssueId,
    string Fingerprint,
    string App,
    string Release,
    string Trigger,
    string Source,
    string Level,
    string Type,
    string Message,
    string Method,
    string RoutePath,
    int? Status,
    string? ErrorCode,
    string? Stack,
    IReadOnlyList<ErrorStackFrame> Frames,
    IReadOnlyList<ErrorBreadcrumbLog> Logs,
    IReadOnlyList<ErrorHostCall> HostCalls,
    IReadOnlyDictionary<string, string> Tags,
    IReadOnlyDictionary<string, string> Extra,
    string? TenantId,
    string? UserHash,
    string? RequestId,
    string? TraceId,
    DateTimeOffset OccurredAt,
    string Node,
    string Region,
    bool HasSymbols = false,
    string? SymbolicationHint = null);

internal sealed record AppErrorStatusCounts(int Open, int Resolved, int Ignored);

internal sealed record AppErrorNodeCoverage(string Node, string Region);

internal sealed record AppErrorMissingNode(string Node, string Region, DateTimeOffset Since, string Reason);

internal sealed record AppErrorCoverage(
    bool Complete,
    IReadOnlyList<AppErrorNodeCoverage> Nodes,
    IReadOnlyList<AppErrorMissingNode> Missing);

internal sealed record AppErrorIssueListResponse(
    string ProjectId,
    string App,
    string Range,
    IReadOnlyList<AppErrorIssueSummary> Items,
    string? NextCursor,
    int Total,
    AppErrorStatusCounts CountsByStatus,
    string DistinctPrecision,
    AppErrorCoverage Coverage);

internal sealed record AppErrorIssueDetailResponse(
    string ProjectId,
    string App,
    string Range,
    AppErrorIssueSummary Issue,
    IReadOnlyList<AppErrorIssueNote> Notes,
    IReadOnlyList<AppErrorEventDetail> Events,
    IReadOnlyList<AppErrorTrendPoint> Trend,
    string DistinctPrecision,
    AppErrorCoverage Coverage);

internal sealed record UpdateErrorIssueRequest(
    string? Status = null,
    string? Assignee = null,
    bool ClearAssignee = false,
    string? ResolvedInRelease = null,
    ErrorIgnoreRule? IgnoreRule = null)
{
    public string? Validate()
    {
        if (Status is not null && !ErrorIssueStatuses.IsValid(Status))
        {
            return "status must be one of open, resolved, ignored.";
        }

        if (Assignee is { Length: > 128 })
        {
            return "assignee must be at most 128 characters.";
        }

        if (ResolvedInRelease is { Length: > 128 })
        {
            return "resolvedInRelease must be at most 128 characters.";
        }

        return IgnoreRule?.Validate();
    }
}

internal sealed record CreateErrorIssueNoteRequest(string Body)
{
    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Body))
        {
            return "body is required.";
        }

        if (Body.Length > 2000)
        {
            return "body must be at most 2000 characters.";
        }

        return null;
    }
}

internal sealed record BulkUpdateErrorIssuesRequest(
    IReadOnlyList<string> IssueIds,
    string? Action = null,
    string? Status = null,
    string? Assignee = null,
    bool ClearAssignee = false,
    string? ResolvedInRelease = null,
    ErrorIgnoreRule? IgnoreRule = null)
{
    public const int MaxBatch = 100;

    public string? Validate()
    {
        if (IssueIds is null || IssueIds.Count == 0 || IssueIds.Count > MaxBatch)
        {
            return $"issueIds must contain between 1 and {MaxBatch} ids.";
        }

        var action = string.IsNullOrWhiteSpace(Action) ? "update" : Action.Trim().ToLowerInvariant();
        if (action is not ("update" or "delete"))
        {
            return "action must be update or delete.";
        }

        for (var i = 0; i < IssueIds.Count; i++)
        {
            if (!ErrorGrouping.IsValidFingerprint(IssueIds[i]))
            {
                return "Every issueId must be a 32-character lowercase hex fingerprint.";
            }
        }

        if (action == "update")
        {
            if (Status is null && Assignee is null && !ClearAssignee && IgnoreRule is null && ResolvedInRelease is null)
            {
                return "Specify at least one field to update.";
            }

            if (Status is not null && !ErrorIssueStatuses.IsValid(Status))
            {
                return "status must be one of open, resolved, ignored.";
            }

            if (Assignee is { Length: > 128 })
            {
                return "assignee must be at most 128 characters.";
            }

            if (ResolvedInRelease is { Length: > 128 })
            {
                return "resolvedInRelease must be at most 128 characters.";
            }

            return IgnoreRule?.Validate();
        }

        return null;
    }
}

internal sealed record BulkUpdateErrorIssuesResponse(int Updated, int Deleted, IReadOnlyList<string> Missing);

internal sealed record DeletedErrorIssueResponse(string IssueId, int DeletedEvents);
