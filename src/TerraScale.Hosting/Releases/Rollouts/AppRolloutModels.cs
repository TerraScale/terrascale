using System.Text.Json;

namespace TerraScale.Hosting;

public static class AppRolloutLimits
{
    public const int MaxPreviews = 20;
    public const int MaxTenantPins = 500;
    public const int MaxPinReasonLength = 256;
    public static readonly TimeSpan PreviewLifetime = TimeSpan.FromDays(7);
    public const int DefaultWindowSeconds = 120;
    public const int MinWindowSeconds = 10;
    public const int MaxWindowSeconds = 900;
    public const int DefaultMinRequests = 50;
    public const int MinMinRequests = 5;
    public const int MaxMinRequests = 100_000;
    public const double DefaultMaxErrorRateDelta = 0.05;
    public const double MinErrorRateDelta = 0.01;
    public const double MaxErrorRateDelta = 1.0;
    public const int DefaultMonitorMinutes = 30;
    public const int MinMonitorMinutes = 1;
    public const int MaxMonitorMinutes = 1440;
}

public enum AppRollbackGuardStatus
{
    Armed,
    Tripped,
    Disarmed,
}

public enum AppRollbackGuardMode
{
    Release,
    Rollout,
}

public sealed record AppPreviewScope(string Id, string Secrets);

public sealed record AppPreviewRecord(
    string Version,
    string ShortVersion,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    AppReleaseRecord Release,
    IReadOnlyDictionary<string, string>? DatabaseOverrides = null,
    IReadOnlyDictionary<string, string>? BucketOverrides = null,
    string? Key = null,
    string Data = "live",
    string Secrets = "preview");

public sealed record PreviewDataSet(string Key, string Data, DateTimeOffset ExpiresAt, PreviewDataResponse Progress);

public sealed record AppRolloutState(
    string BaselineVersion,
    AppReleaseRecord Candidate,
    int Percentage,
    DateTimeOffset StartedAt,
    DateTimeOffset UpdatedAt,
    string Salt);

public sealed record AppAutoRollbackConfig(
    bool Enabled = true,
    int? WindowSeconds = null,
    int? MinRequests = null,
    double? MaxErrorRateDelta = null,
    int? MonitorMinutes = null);

public sealed record AppAutoRollbackPolicy(
    int WindowSeconds,
    int MinRequests,
    double MaxErrorRateDelta,
    int MonitorMinutes)
{
    public static AppAutoRollbackPolicy Default { get; } = new(
        AppRolloutLimits.DefaultWindowSeconds,
        AppRolloutLimits.DefaultMinRequests,
        AppRolloutLimits.DefaultMaxErrorRateDelta,
        AppRolloutLimits.DefaultMonitorMinutes);

    public static AppAutoRollbackPolicyResult Validate(AppAutoRollbackConfig? config)
    {
        if (config is null || !config.Enabled)
        {
            return Default;
        }

        var window = config.WindowSeconds ?? AppRolloutLimits.DefaultWindowSeconds;
        if (window is < AppRolloutLimits.MinWindowSeconds or > AppRolloutLimits.MaxWindowSeconds)
        {
            return HostingError.Invalid($"autoRollback.windowSeconds must be between {AppRolloutLimits.MinWindowSeconds} and {AppRolloutLimits.MaxWindowSeconds}.");
        }

        var minReq = config.MinRequests ?? AppRolloutLimits.DefaultMinRequests;
        if (minReq is < AppRolloutLimits.MinMinRequests or > AppRolloutLimits.MaxMinRequests)
        {
            return HostingError.Invalid($"autoRollback.minRequests must be between {AppRolloutLimits.MinMinRequests} and {AppRolloutLimits.MaxMinRequests}.");
        }

        var delta = config.MaxErrorRateDelta ?? AppRolloutLimits.DefaultMaxErrorRateDelta;
        if (double.IsNaN(delta) || double.IsInfinity(delta) || delta is < AppRolloutLimits.MinErrorRateDelta or > AppRolloutLimits.MaxErrorRateDelta)
        {
            return HostingError.Invalid($"autoRollback.maxErrorRateDelta must be between {AppRolloutLimits.MinErrorRateDelta} and {AppRolloutLimits.MaxErrorRateDelta}.");
        }

        var monitor = config.MonitorMinutes ?? AppRolloutLimits.DefaultMonitorMinutes;
        if (monitor is < AppRolloutLimits.MinMonitorMinutes or > AppRolloutLimits.MaxMonitorMinutes)
        {
            return HostingError.Invalid($"autoRollback.monitorMinutes must be between {AppRolloutLimits.MinMonitorMinutes} and {AppRolloutLimits.MaxMonitorMinutes}.");
        }

        return new AppAutoRollbackPolicy(window, minReq, delta, monitor);
    }
}

public sealed record AppRollbackGuardState(
    AppRollbackGuardStatus Status,
    AppRollbackGuardMode Mode,
    string TargetVersion,
    string PreviousVersion,
    DateTimeOffset ArmedAt,
    DateTimeOffset ExpiresAt,
    AppAutoRollbackPolicy Policy,
    double BaselineErrorRate = 0,
    long BaselineRequests = 0,
    long BaselineErrors = 0,
    DateTimeOffset? TrippedAt = null,
    string? TripReason = null,
    long ObservedRequests = 0,
    long ObservedErrors = 0,
    double ObservedErrorRate = 0,
    int NodesReporting = 0);

public sealed record AppTenantPinRecord(
    string TenantId,
    string Version,
    DateTimeOffset PinnedAt,
    string? Reason = null,
    string? SetBy = null);

public sealed record AppTenantPinsState(
    IReadOnlyDictionary<string, AppTenantPinRecord> Pins,
    IReadOnlyDictionary<string, AppReleaseRecord> Releases);

public sealed record AppRolloutRecord(
    AppKey Key,
    IReadOnlyList<AppReleaseRecord> Releases,
    IReadOnlyList<AppPreviewRecord> Previews,
    AppRolloutState? Rollout,
    AppRollbackGuardState? RollbackGuard,
    DateTimeOffset UpdatedAt,
    AppTenantPinsState? TenantPins = null,
    IReadOnlyList<PreviewDataSet>? Pending = null)
{
    public string Version => Releases[0].Version;
    public bool NeedsRedeploy => Releases[0].NeedsRedeploy;
}

public readonly record struct AppWindowSample(long Total, long Errors)
{
    public double ErrorRate => Total > 0 ? (double)Errors / Total : 0.0;
}

public sealed record CreateAppPreviewRequest(
    JsonElement Manifest,
    string Module,
    IReadOnlyList<AppAssetEntry>? Assets = null,
    IReadOnlyDictionary<string, string>? DatabaseOverrides = null,
    IReadOnlyDictionary<string, string>? BucketOverrides = null,
    string? ExpectedVersion = null,
    AppDeployInfo? Deploy = null,
    string? Key = null,
    string? Data = null,
    IReadOnlyList<string>? RequiredSecrets = null);

public sealed record PromoteAppPreviewRequest(
    string? ExpectedVersion = null,
    AppAutoRollbackConfig? AutoRollback = null,
    string? Key = null);

public sealed record DeletedAppPreviewResponse(string Version, string ShortVersion, bool Deleted);

public sealed record HostedPreviewInfo(
    string ProjectId,
    string Name,
    string Version,
    string ShortVersion,
    string Url,
    string Host,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    bool SharesLiveDatabases,
    bool SharesLiveBuckets,
    string BindingWarning,
    IReadOnlyDictionary<string, string> EffectiveDatabases,
    IReadOnlyDictionary<string, string> EffectiveBuckets,
    IReadOnlyDictionary<string, string>? DatabaseOverrides,
    IReadOnlyDictionary<string, string>? BucketOverrides,
    bool CronsEnabled,
    bool QueuesEnabled,
    string? ModuleSha256,
    long ModuleBytes,
    string? AssetIndexSha256,
    int AssetCount,
    long AssetBytes,
    AppReleaseTimings? Timings = null,
    string? Key = null,
    string Data = "live",
    string CopyState = "ready",
    string Secrets = "preview");

public sealed record PreviewDataRequest(string Key, JsonElement Manifest, string Data, bool Refresh = false);
public sealed record PreviewDatabase(string Bind, string Source, string Name, long DocumentsCopied, long DocumentsTotal, string State);
public sealed record PreviewDataResponse(string State, IReadOnlyList<PreviewDatabase> Databases, string? Error = null, string? Reason = null);

public sealed record HostedPreviewList(IReadOnlyList<HostedPreviewInfo> Items);

public sealed record StartAppRolloutRequest(
    int Percentage,
    string? Version = null,
    JsonElement? Manifest = null,
    string? Module = null,
    IReadOnlyList<AppAssetEntry>? Assets = null,
    string? ExpectedVersion = null,
    AppAutoRollbackConfig? AutoRollback = null,
    AppDeployInfo? Deploy = null);

public sealed record UpdateAppRolloutRequest(
    int Percentage,
    string? ExpectedCandidateVersion = null);

public sealed record FinishAppRolloutRequest(
    string? ExpectedCandidateVersion = null,
    AppAutoRollbackConfig? AutoRollback = null);

public sealed record AbortAppRolloutRequest(
    string? ExpectedCandidateVersion = null);

public sealed record DeployGuardedAppRequest(
    JsonElement Manifest,
    string Module,
    IReadOnlyList<AppAssetEntry>? Assets = null,
    string? ExpectedVersion = null,
    bool CreateOnly = false,
    AppAutoRollbackConfig? AutoRollback = null,
    AppDeployInfo? Deploy = null);

public sealed record ArmAutoRollbackRequest(
    string? ExpectedVersion = null,
    string? PreviousVersion = null,
    AppAutoRollbackConfig? Policy = null);

public sealed record HostedRolloutInfo(
    string BaselineVersion,
    string CandidateVersion,
    string CandidateShortVersion,
    int Percentage,
    DateTimeOffset StartedAt,
    DateTimeOffset UpdatedAt);

public sealed record HostedRollbackGuardInfo(
    string Status,
    string Mode,
    string TargetVersion,
    string PreviousVersion,
    DateTimeOffset ArmedAt,
    DateTimeOffset ExpiresAt,
    int WindowSeconds,
    int MinRequests,
    double MaxErrorRateDelta,
    double BaselineErrorRate,
    long BaselineRequests,
    long BaselineErrors,
    DateTimeOffset? TrippedAt,
    string? TripReason,
    long ObservedRequests,
    long ObservedErrors,
    double ObservedErrorRate,
    int NodesReporting);

public sealed record HostedAppRolloutStatus(
    string ProjectId,
    string Name,
    string Url,
    string ActiveVersion,
    DateTimeOffset UpdatedAt,
    HostedRolloutInfo? Rollout,
    HostedRollbackGuardInfo? RollbackGuard);

public sealed record HostedRolloutAppInfo(
    string ProjectId,
    string Name,
    string Url,
    string Version,
    DateTimeOffset UpdatedAt,
    bool NeedsRedeploy,
    IReadOnlyList<HostedReleaseInfo> Releases,
    HostedRolloutInfo? Rollout,
    HostedRollbackGuardInfo? RollbackGuard,
    IReadOnlyList<HostedPreviewInfo> Previews);

public sealed record AppLiveWindowInfo(
    int WindowSeconds,
    long TargetRequests,
    long TargetErrors,
    double TargetErrorRate,
    long BaselineRequests,
    long BaselineErrors,
    double BaselineErrorRate,
    int NodesReporting);

public sealed record HostedAutoRollbackStatus(
    string ProjectId,
    string Name,
    string ActiveVersion,
    HostedRollbackGuardInfo? RollbackGuard,
    AppLiveWindowInfo? LiveWindow = null);

public sealed record AppAutoRollbackEvaluation(
    string Reason,
    long TargetRequests,
    long TargetErrors,
    double TargetErrorRate,
    long BaselineRequests,
    long BaselineErrors,
    double BaselineErrorRate,
    int WindowSeconds,
    int NodesReporting);

public sealed record AppAutoRollbackTripped(
    AppKey Key,
    AppRollbackGuardMode Mode,
    string FromVersion,
    string ToVersion,
    string Reason,
    long TargetRequests,
    long TargetErrors,
    double TargetErrorRate,
    long BaselineRequests,
    long BaselineErrors,
    double BaselineErrorRate,
    int WindowSeconds,
    int NodesReporting,
    DateTimeOffset TrippedAt);

public sealed record AppAutoRollbackSkipped(string Reason);

public sealed record SetTenantPinRequest(
    string Version,
    string? Reason = null,
    string? ExpectedVersion = null);

public sealed record ActivatePinnedReleaseRequest(
    string? ExpectedVersion = null,
    AppAutoRollbackConfig? AutoRollback = null);

public sealed record HostedTenantPinInfo(
    string TenantId,
    string Version,
    string ShortVersion,
    DateTimeOffset PinnedAt,
    string? Reason);

public sealed record HostedTenantPinList(
    string ProjectId,
    string Name,
    string ActiveVersion,
    IReadOnlyList<HostedTenantPinInfo> Items);

public sealed record DeletedTenantPinResponse(
    string TenantId,
    string Version,
    bool Deleted);

public sealed record ActivatedPinnedReleaseInfo(
    HostedRolloutAppInfo App,
    string ActivatedVersion,
    int ClearedPinCount,
    IReadOnlyList<string> ClearedTenantIds);

public readonly union AppAutoRollbackPolicyResult(AppAutoRollbackPolicy, HostingError);
public readonly union AppRolloutRecordResult(AppRolloutRecord, HostingError);
public readonly union AppRolloutRecordsResult(IReadOnlyList<AppRolloutRecord>, HostingError);
public readonly union HostedPreviewResult(HostedPreviewInfo, HostingError);
public readonly union HostedPreviewListResult(HostedPreviewList, HostingError);
public readonly union DeletedAppPreviewResult(DeletedAppPreviewResponse, HostingError);
public readonly union HostedAppRolloutStatusResult(HostedAppRolloutStatus, HostingError);
public readonly union HostedRolloutAppResult(HostedRolloutAppInfo, HostingError);
public readonly union HostedAutoRollbackStatusResult(HostedAutoRollbackStatus, HostingError);
public readonly union AppAutoRollbackDecision(AppAutoRollbackTripped, AppAutoRollbackSkipped, HostingError);
public readonly union HostedTenantPinResult(HostedTenantPinInfo, HostingError);
public readonly union HostedTenantPinListResult(HostedTenantPinList, HostingError);
public readonly union DeletedTenantPinResult(DeletedTenantPinResponse, HostingError);
public readonly union ActivatedPinnedReleaseResult(ActivatedPinnedReleaseInfo, HostingError);
