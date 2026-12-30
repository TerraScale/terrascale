using System.Text.Json;

namespace TerraScale;

public sealed record AppAutoRollbackConfig(
    bool Enabled = true,
    int? WindowSeconds = null,
    int? MinRequests = null,
    double? MaxErrorRateDelta = null,
    int? MonitorMinutes = null);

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
    long AssetBytes);

public sealed record HostedPreviewList(IReadOnlyList<HostedPreviewInfo> Items);

public sealed record CreateAppPreviewRequest(
    JsonElement Manifest,
    string Module,
    IReadOnlyList<AppAssetEntry>? Assets = null,
    IReadOnlyDictionary<string, string>? DatabaseOverrides = null,
    IReadOnlyDictionary<string, string>? BucketOverrides = null,
    string? ExpectedVersion = null);

public sealed record PromoteAppPreviewRequest(
    string? ExpectedVersion = null,
    AppAutoRollbackConfig? AutoRollback = null);

public sealed record DeletedAppPreviewResponse(string Version, string ShortVersion, bool Deleted);

public sealed record AppRolloutInfo(
    string BaselineVersion,
    string CandidateVersion,
    string CandidateShortVersion,
    int Percentage,
    DateTimeOffset StartedAt,
    DateTimeOffset UpdatedAt);

public sealed record HostedAppRolloutStatus(
    string ProjectId,
    string Name,
    string Url,
    string ActiveVersion,
    DateTimeOffset UpdatedAt,
    AppRolloutInfo? Rollout,
    HostedRollbackGuardInfo? RollbackGuard);

public sealed record HostedRolloutAppInfo(
    string ProjectId,
    string Name,
    string Url,
    string Version,
    DateTimeOffset UpdatedAt,
    bool NeedsRedeploy,
    IReadOnlyList<HostedReleaseInfo> Releases,
    AppRolloutInfo? Rollout = null,
    HostedRollbackGuardInfo? RollbackGuard = null,
    IReadOnlyList<HostedPreviewInfo>? Previews = null);

public sealed record StartAppRolloutRequest(
    int Percentage,
    string? Version = null,
    JsonElement? Manifest = null,
    string? Module = null,
    IReadOnlyList<AppAssetEntry>? Assets = null,
    string? ExpectedVersion = null,
    AppAutoRollbackConfig? AutoRollback = null);

public sealed record UpdateAppRolloutRequest(int Percentage, string? ExpectedCandidateVersion = null);

public sealed record FinishAppRolloutRequest(
    string? ExpectedCandidateVersion = null,
    AppAutoRollbackConfig? AutoRollback = null);

public sealed record AbortAppRolloutRequest(string? ExpectedCandidateVersion = null);

public sealed record ArmAutoRollbackRequest(
    string? ExpectedVersion = null,
    string? PreviousVersion = null,
    AppAutoRollbackConfig? Policy = null);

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

public readonly union AppPreviewListOutcome(HostedPreviewList, ApiFailure) : ISdkOutcome<AppPreviewListOutcome>
{
    static AppPreviewListOutcome ISdkOutcome<AppPreviewListOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union AppPreviewOutcome(HostedPreviewInfo, ApiFailure) : ISdkOutcome<AppPreviewOutcome>
{
    static AppPreviewOutcome ISdkOutcome<AppPreviewOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union DeleteAppPreviewOutcome(DeletedAppPreviewResponse, ApiFailure) : ISdkOutcome<DeleteAppPreviewOutcome>
{
    static DeleteAppPreviewOutcome ISdkOutcome<DeleteAppPreviewOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union AppRolloutStatusOutcome(HostedAppRolloutStatus, ApiFailure) : ISdkOutcome<AppRolloutStatusOutcome>
{
    static AppRolloutStatusOutcome ISdkOutcome<AppRolloutStatusOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union RolloutAppOutcome(HostedRolloutAppInfo, ApiFailure) : ISdkOutcome<RolloutAppOutcome>
{
    static RolloutAppOutcome ISdkOutcome<RolloutAppOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union AutoRollbackStatusOutcome(HostedAutoRollbackStatus, ApiFailure) : ISdkOutcome<AutoRollbackStatusOutcome>
{
    static AutoRollbackStatusOutcome ISdkOutcome<AutoRollbackStatusOutcome>.FromFailure(ApiFailure failure) => failure;
}
