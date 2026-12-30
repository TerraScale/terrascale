using System.Security.Cryptography;
using System.Text;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Observe.Errors;

internal sealed record AppErrorAlertRule(
    string ProjectId,
    string App,
    bool Enabled = false,
    bool NewIssueEnabled = true,
    bool RegressionEnabled = true,
    bool SpikeEnabled = true,
    long SpikeThreshold = 50,
    int SpikeWindowMinutes = 5,
    double SpikeMultiplier = 3.0,
    int SpikeCooldownMinutes = 30,
    bool EmailEnabled = true,
    bool WebhookEnabled = true,
    bool Configured = false,
    DateTimeOffset? UpdatedAt = null,
    string? UpdatedBy = null)
{
    public const long DefaultSpikeThreshold = 50;
    public const long MaxSpikeThreshold = 1_000_000;
    public const int DefaultSpikeWindowMinutes = 5;
    public const int MaxSpikeWindowMinutes = 60;
    public const double DefaultSpikeMultiplier = 3.0;
    public const double MaxSpikeMultiplier = 100.0;
    public const int DefaultSpikeCooldownMinutes = 30;
    public const int MaxSpikeCooldownMinutes = 1_440;

    public static AppErrorAlertRule Default(string projectId, string app) => new(projectId, app);

    public AppErrorAlertRuleResponse ToResponse() => new(
        ProjectId,
        App,
        Enabled,
        NewIssueEnabled,
        RegressionEnabled,
        SpikeEnabled,
        SpikeThreshold,
        SpikeWindowMinutes,
        SpikeMultiplier,
        SpikeCooldownMinutes,
        EmailEnabled,
        WebhookEnabled,
        Configured,
        UpdatedAt,
        UpdatedBy);
}

internal sealed record PutAppErrorAlertRuleRequest(
    bool Enabled,
    bool NewIssueEnabled = true,
    bool RegressionEnabled = true,
    bool SpikeEnabled = true,
    long SpikeThreshold = AppErrorAlertRule.DefaultSpikeThreshold,
    int SpikeWindowMinutes = AppErrorAlertRule.DefaultSpikeWindowMinutes,
    double SpikeMultiplier = AppErrorAlertRule.DefaultSpikeMultiplier,
    int SpikeCooldownMinutes = AppErrorAlertRule.DefaultSpikeCooldownMinutes,
    bool EmailEnabled = true,
    bool WebhookEnabled = true)
{
    public string? Validate()
    {
        if (SpikeThreshold < 1 || SpikeThreshold > AppErrorAlertRule.MaxSpikeThreshold)
        {
            return $"spikeThreshold must be between 1 and {AppErrorAlertRule.MaxSpikeThreshold}.";
        }

        if (SpikeWindowMinutes < 1 || SpikeWindowMinutes > AppErrorAlertRule.MaxSpikeWindowMinutes)
        {
            return $"spikeWindowMinutes must be between 1 and {AppErrorAlertRule.MaxSpikeWindowMinutes}.";
        }

        if (!double.IsFinite(SpikeMultiplier) || SpikeMultiplier < 1.0 || SpikeMultiplier > AppErrorAlertRule.MaxSpikeMultiplier)
        {
            return $"spikeMultiplier must be a finite number between 1.0 and {AppErrorAlertRule.MaxSpikeMultiplier:0.#}.";
        }

        if (SpikeCooldownMinutes < 1 || SpikeCooldownMinutes > AppErrorAlertRule.MaxSpikeCooldownMinutes)
        {
            return $"spikeCooldownMinutes must be between 1 and {AppErrorAlertRule.MaxSpikeCooldownMinutes}.";
        }

        return null;
    }
}

internal sealed record AppErrorAlertRuleResponse(
    string ProjectId,
    string App,
    bool Enabled,
    bool NewIssueEnabled,
    bool RegressionEnabled,
    bool SpikeEnabled,
    long SpikeThreshold,
    int SpikeWindowMinutes,
    double SpikeMultiplier,
    int SpikeCooldownMinutes,
    bool EmailEnabled,
    bool WebhookEnabled,
    bool Configured,
    DateTimeOffset? UpdatedAt,
    string? UpdatedBy);

internal sealed record AppErrorSpikeState(
    string ProjectId,
    string App,
    string Status,
    long Episode,
    long LastFiredEpoch,
    long CooldownUntilEpoch,
    double LastValue,
    double LastLimit,
    long UpdatedAtEpoch)
{
    public static AppErrorSpikeState Initial(string projectId, string app, long nowEpoch) =>
        new(projectId, app, "normal", 0, 0, 0, 0, 0, nowEpoch);
}

internal readonly record struct ErrorTrendWindow(string Range, bool UseMinutes, long StartEpoch, long EndEpoch, long StepSeconds)
{
    public const long MinuteStep = 60;
    public const long HourStep = 3600;
    public const long DayStep = 86400;

    public static ErrorTrendWindowOutcome Resolve(string? range, DateTimeOffset now)
    {
        var epoch = now.ToUnixTimeSeconds();
        var normalized = string.IsNullOrWhiteSpace(range) ? "24h" : range.Trim().ToLowerInvariant();
        return normalized switch
        {
            "1h" => Build(normalized, true, epoch, 300, 12),
            "6h" => Build(normalized, true, epoch, 1800, 12),
            "24h" => Build(normalized, false, epoch, HourStep, 24),
            "7d" => Build(normalized, false, epoch, HourStep * 6, 28),
            "30d" => Build(normalized, false, epoch, DayStep, 30),
            var other => new AppErrorInvalidRequest("invalid_range", $"range '{other}' must be one of 1h, 6h, 24h, 7d, 30d."),
        };
    }

    public long Floor(long epoch) => Floor(epoch, StepSeconds);

    public static long Floor(long epoch, long step) => epoch - (((epoch % step) + step) % step);

    private static ErrorTrendWindow Build(string range, bool useMinutes, long epoch, long step, int points)
    {
        var end = Floor(epoch, step) + step;
        return new ErrorTrendWindow(range, useMinutes, end - (step * points), end, step);
    }
}

internal sealed record AppErrorPartialBucket(long BucketEpoch, long Count);

internal sealed record AppErrorPartialIssue(
    string Fingerprint,
    long Count,
    long DroppedCount,
    long FirstSeenMs,
    long LastSeenMs,
    string FirstRelease,
    string LastRelease,
    IReadOnlyList<string> Releases,
    string UserSketchBase64,
    string TenantSketchBase64,
    string Type,
    string Title,
    string Culprit,
    string Level,
    string Source,
    IReadOnlyList<AppErrorPartialBucket> Trend);

internal sealed record AppErrorPartialResponse(
    string Node,
    string Region,
    IReadOnlyList<AppErrorPartialIssue> Issues, IReadOnlyList<string>? TenantMatches = null);

internal sealed record AppErrorPartialDetailResponse(
    string Node,
    string Region,
    AppErrorPartialIssue? Issue,
    IReadOnlyList<AppErrorEventDetail> Events);

internal sealed record AppErrorPartialSpikeResponse(
    string Node,
    string Region,
    long RecentCount,
    long BaselineCount,
    long BaselineHours);

internal sealed record AppErrorLocalSummary(IReadOnlyList<AppErrorPartialIssue> Issues, IReadOnlyList<string>? TenantMatches = null);

internal sealed record AppErrorLocalDetail(AppErrorPartialIssue? Issue, IReadOnlyList<AppErrorEventDetail> Events);

internal sealed record AppErrorLocalSpike(long RecentCount, long BaselineCount, long BaselineHours);

internal sealed record AppErrorPeerUnreachable(string Node, string Reason, long StartedTimestamp);

internal sealed record AppErrorPeerRejected(string Node, int StatusCode, string Reason, long StartedTimestamp);

internal readonly record struct AppErrorPeerReady(string Node);

internal readonly record struct AppErrorStorageFailure(string Message);

internal readonly record struct AppErrorNotFound(string Message);

internal sealed record AppErrorInvalidRequest(string Code, string Message);

internal readonly record struct AppErrorFlushed(int Issues, int Events);

internal readonly union ErrorTrendWindowOutcome(ErrorTrendWindow, AppErrorInvalidRequest);

internal readonly union AppErrorIssueLoadOutcome(AppErrorIssueRecord, AppErrorNotFound, AppErrorStorageFailure);

internal readonly union AppErrorIssueSaveOutcome(AppErrorIssueRecord, AppErrorStorageFailure);

internal readonly union AppErrorIssueListOutcome(AppErrorIssueListResponse, AppErrorInvalidRequest, AppErrorStorageFailure);

internal readonly union AppErrorIssueDetailOutcome(AppErrorIssueDetailResponse, AppErrorNotFound, AppErrorInvalidRequest, AppErrorStorageFailure);

internal readonly union AppErrorAlertRuleOutcome(AppErrorAlertRule, AppErrorStorageFailure);

internal readonly union AppErrorPartialOutcome(AppErrorPartialResponse, AppErrorPeerUnreachable, AppErrorPeerRejected);

internal readonly union AppErrorPartialDetailOutcome(AppErrorPartialDetailResponse, AppErrorPeerUnreachable, AppErrorPeerRejected);

internal readonly union AppErrorPartialSpikeOutcome(AppErrorPartialSpikeResponse, AppErrorPeerUnreachable, AppErrorPeerRejected);

internal readonly union AppErrorProbeOutcome(AppErrorPeerReady, AppErrorPeerUnreachable, AppErrorPeerRejected);

internal readonly union AppErrorFlushOutcome(AppErrorFlushed, AppErrorStorageFailure);

internal readonly union AppErrorLocalSummaryOutcome(AppErrorLocalSummary, AppErrorStorageFailure);

internal readonly union AppErrorLocalDetailOutcome(AppErrorLocalDetail, AppErrorStorageFailure);

internal readonly union AppErrorLocalSpikeOutcome(AppErrorLocalSpike, AppErrorStorageFailure);

internal readonly record struct AppErrorIssueDelta(
    AppKey Key,
    string Fingerprint,
    long Count,
    long DroppedCount,
    long FirstSeenMs,
    long LastSeenMs,
    string FirstRelease,
    string LastRelease,
    IReadOnlyList<string> Releases,
    byte[] UserSketch,
    byte[] TenantSketch,
    string Type,
    string Title,
    string Culprit,
    string Level,
    string Source,
    IReadOnlyDictionary<long, long> MinuteCounts,
    IReadOnlyDictionary<long, long> HourCounts);

internal sealed record StoredErrorEvent(
    string EventId,
    AppKey Key,
    string Fingerprint,
    long OccurredAtMs,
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
    string? TenantId,
    string? UserHash,
    string? RequestId,
    string? TraceId,
    string? Stack,
    IReadOnlyList<ErrorStackFrame> Frames,
    IReadOnlyList<ErrorBreadcrumbLog> Logs,
    IReadOnlyList<ErrorHostCall> HostCalls,
    IReadOnlyDictionary<string, string> Tags,
    IReadOnlyDictionary<string, string> Extra,
    string PayloadJson,
    int SizeBytes);

internal static class ErrorIds
{
    public static string IssueDocId(AppKey key, string fingerprint)
    {
        var raw = Encoding.UTF8.GetBytes($"{key.Id}:{fingerprint}");
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(raw, hash);
        return "err_" + Convert.ToHexStringLower(hash[..16]);
    }

    public static string SpikeStateDocId(AppKey key)
    {
        var direct = $"{key.Id}_spike";
        if (direct.Length <= 128)
        {
            return direct;
        }

        var raw = Encoding.UTF8.GetBytes($"{key.Id}:spike");
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(raw, hash);
        return "errst_" + Convert.ToHexStringLower(hash[..16]);
    }
}
