using System.Text.Json;
using System.Text.Json.Serialization;

namespace TerraScale.Hosting;

public static class AppReleaseLimits
{
    public const int MaxReleases = 20;
    public const int MaxAssetIndexBytes = 16 * 1024 * 1024;
    public const int MaxAssetPathLength = 512;
    public const int MaxAssetDepth = 16;
    public const int MaxContentTypeLength = 255;
    public static readonly TimeSpan BlobGracePeriod = TimeSpan.FromHours(1);
}

public sealed record AppAssetEntry(string Path, string Sha256, string ContentType, long Bytes);

public sealed record AppReleaseRecord(
    string Version,
    DateTimeOffset CreatedAt,
    string? ModuleSha256,
    long ModuleBytes,
    JsonElement? Manifest,
    string? AssetIndexSha256,
    int AssetCount,
    long AssetBytes,
    bool NeedsRedeploy = false,
    AppReleaseTimings? Timings = null)
{
    [JsonIgnore]
    internal JsonElement? LegacyRaw { get; init; }
}

public sealed record AppReleaseAppRecord(
    AppKey Key,
    IReadOnlyList<AppReleaseRecord> Releases,
    DateTimeOffset UpdatedAt)
{
    public string Version => Releases[0].Version;
    public bool NeedsRedeploy => Releases[0].NeedsRedeploy;
}

public sealed record AppReleaseAppRecords(IReadOnlyList<AppReleaseAppRecord> Items);
public sealed record AppReleaseChanged(AppKey Key, string Version);
public sealed record AppReleaseLookupEntry(AppKey Key, AppReleaseRecord Release, DateTimeOffset UpdatedAt);

public sealed record CreateAppReleaseRequest(
    JsonElement Manifest,
    string Module,
    IReadOnlyList<AppAssetEntry>? Assets = null,
    string? ExpectedVersion = null,
    bool CreateOnly = false,
    AppDeployInfo? Deploy = null);

public sealed record MissingBlobsRequest(IReadOnlyList<string> Digests);
public sealed record MissingBlobsResponse(IReadOnlyList<string> Missing);

public sealed record AppDeployInfo(
    long? BuildMs,
    long? UploadMs,
    long? ElapsedMs,
    bool? BuildCached,
    string? Commit,
    string? Branch);

public sealed record AppReleaseTimings(
    long? BuildMs,
    long? UploadMs,
    long ActivateMs,
    long TotalMs,
    bool? BuildCached,
    string? Commit,
    string? Branch);

public sealed record HostedReleaseInfo(
    string Version,
    DateTimeOffset CreatedAt,
    string? ModuleSha256,
    long ModuleBytes,
    JsonElement? Manifest,
    string? AssetIndexSha256,
    int AssetCount,
    long AssetBytes,
    bool NeedsRedeploy,
    AppReleaseTimings? Timings = null);

public sealed record HostedReleaseAppInfo(
    string ProjectId,
    string Name,
    string Url,
    string Version,
    DateTimeOffset UpdatedAt,
    bool NeedsRedeploy,
    IReadOnlyList<HostedReleaseInfo> Releases)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Message => NeedsRedeploy ? "Redeploy this app in the current format to serve requests." : null;
}

public sealed record HostedReleaseAppList(IReadOnlyList<HostedReleaseAppInfo> Items);

public delegate ValueTask<HostingResult> AppPreflight(AppModuleSource source, CancellationToken cancellationToken);
public delegate ValueTask<HostingResult> AppModuleWarm(AppModuleSource source, CancellationToken cancellationToken);

public readonly union AppReleaseAppRecordResult(AppReleaseAppRecord, HostingError);
public readonly union AppReleaseAppRecordsResult(AppReleaseAppRecords, HostingError);
public readonly union HostedReleaseAppResult(HostedReleaseAppInfo, HostingError);
public readonly union HostedReleaseListResult(HostedReleaseAppList, HostingError);
public readonly union AppReleaseLookupResult(AppReleaseLookupEntry, HostingError);
public readonly union AppAssetIndexResult(IReadOnlyList<AppAssetEntry>, HostingError);
