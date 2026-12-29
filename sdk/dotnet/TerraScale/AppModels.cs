using System.IO.Compression;
using System.Text.Json;

namespace TerraScale;

public sealed record AppDatabase(string Name, string Id, bool ReadOnly);
public sealed record AppRelease(string Version, DateTimeOffset CreatedAt, int Bytes, AppDatabase? Database = null,
    IReadOnlyList<string>? Queues = null);

public sealed record HostedAppInfo(
    string ProjectId,
    string Name,
    string Url,
    string Version,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<AppRelease> Releases);

public sealed record HostedAppList(IReadOnlyList<HostedAppInfo> Items);

public sealed record AppAssetEntry(string Path, string Sha256, string ContentType, long Bytes);

public sealed record HostedReleaseInfo(
    string Version,
    DateTimeOffset CreatedAt,
    string? ModuleSha256,
    long ModuleBytes,
    JsonElement? Manifest,
    string? AssetIndexSha256,
    int AssetCount,
    long AssetBytes,
    bool NeedsRedeploy);

public sealed record HostedReleaseAppInfo(
    string ProjectId,
    string Name,
    string Url,
    string Version,
    DateTimeOffset UpdatedAt,
    bool NeedsRedeploy,
    IReadOnlyList<HostedReleaseInfo> Releases);

public sealed record HostedReleaseAppList(IReadOnlyList<HostedReleaseAppInfo> Items);

public sealed record DeletedAppResponse(
    string Id,
    string Name,
    int BlobsDeleted,
    int SecretsDeleted,
    int JobsDeleted,
    int TicksDeleted,
    int RoomsClosed);

public sealed record MissingBlobsRequest(IReadOnlyList<string> Digests);

public sealed record MissingBlobsResponse(IReadOnlyList<string> Missing);

public sealed record AppBlobInfo(string Sha256, long Bytes);

public sealed record CreateAppReleaseRequest(
    JsonElement Manifest,
    string Module,
    IReadOnlyList<AppAssetEntry>? Assets = null,
    string? ExpectedVersion = null,
    bool CreateOnly = false);

public sealed record InvokeHostedAppRequest(
    string Path,
    string? Method = null,
    string? Query = null,
    IReadOnlyList<string[]>? Headers = null,
    string? Body = null,
    string? BodyEncoding = null,
    string? ExpectedVersion = null,
    string? Export = null);

public sealed record InvokeHostedAppResponse(
    int Status,
    IReadOnlyList<string[]> Headers,
    string Body,
    string BodyEncoding,
    string Version,
    int DurationMs);

public sealed record DeployAppRequest(byte[] Component, string? ExpectedVersion = null, string? Database = null, bool ReadOnly = false,
    bool CreateOnly = false, IReadOnlyList<string>? Queues = null)
{
    public const int MaxPackageBytes = 1024 * 1024;
    public const int MaxComponentBytes = 4 * MaxPackageBytes;

    public DeployAppRequest Compressed()
    {
        if (Component is not { Length: > 32768 and <= MaxComponentBytes } || !Component.AsSpan().StartsWith("\0asm"u8))
        {
            return this;
        }
        var packed = Compress(Component.Length > 2 * MaxPackageBytes ? CompressionLevel.Optimal : CompressionLevel.Fastest);
        if (packed.Length > MaxPackageBytes)
        {
            packed = Compress(CompressionLevel.SmallestSize);
        }
        return packed.Length < Component.Length ? this with { Component = packed } : this;
    }

    private byte[] Compress(CompressionLevel level)
    {
        using var buffer = new MemoryStream();
        using (var archive = new GZipStream(buffer, level, leaveOpen: true))
        {
            archive.Write(Component);
        }
        return buffer.ToArray();
    }
}

public sealed record RollbackAppRequest(string? Version = null, string? ExpectedVersion = null);

public sealed record InvokeAppRequest(string Path, string Body, string? ExpectedVersion = null);

public sealed record InvokeAppResponse(int Status, string Body, string Format, string Version);

public readonly union ListAppsOutcome(HostedReleaseAppList, ApiFailure) : ISdkOutcome<ListAppsOutcome>
{
    static ListAppsOutcome ISdkOutcome<ListAppsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union GetAppOutcome(HostedReleaseAppInfo, ApiFailure) : ISdkOutcome<GetAppOutcome>
{
    static GetAppOutcome ISdkOutcome<GetAppOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union DeployAppOutcome(HostedAppInfo, ApiFailure) : ISdkOutcome<DeployAppOutcome>
{
    static DeployAppOutcome ISdkOutcome<DeployAppOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union RollbackAppOutcome(HostedReleaseAppInfo, ApiFailure) : ISdkOutcome<RollbackAppOutcome>
{
    static RollbackAppOutcome ISdkOutcome<RollbackAppOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union InvokeAppOutcome(InvokeAppResponse, ApiFailure) : ISdkOutcome<InvokeAppOutcome>
{
    static InvokeAppOutcome ISdkOutcome<InvokeAppOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union InvokeHostedAppOutcome(InvokeHostedAppResponse, ApiFailure) : ISdkOutcome<InvokeHostedAppOutcome>
{
    static InvokeHostedAppOutcome ISdkOutcome<InvokeHostedAppOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union DeleteAppOutcome(DeletedAppResponse, ApiFailure) : ISdkOutcome<DeleteAppOutcome>
{
    static DeleteAppOutcome ISdkOutcome<DeleteAppOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union MissingBlobsOutcome(MissingBlobsResponse, ApiFailure) : ISdkOutcome<MissingBlobsOutcome>
{
    static MissingBlobsOutcome ISdkOutcome<MissingBlobsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union UploadAppBlobOutcome(AppBlobInfo, ApiFailure) : ISdkOutcome<UploadAppBlobOutcome>
{
    static UploadAppBlobOutcome ISdkOutcome<UploadAppBlobOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union CreateAppReleaseOutcome(HostedReleaseAppInfo, ApiFailure) : ISdkOutcome<CreateAppReleaseOutcome>
{
    static CreateAppReleaseOutcome ISdkOutcome<CreateAppReleaseOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union DeployReleaseOutcome(HostedReleaseAppInfo, ApiFailure) : ISdkOutcome<DeployReleaseOutcome>
{
    static DeployReleaseOutcome ISdkOutcome<DeployReleaseOutcome>.FromFailure(ApiFailure failure) => failure;
}
