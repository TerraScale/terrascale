using System.IO.Compression;
using System.Text;

namespace TerraScale.Sdk;

public sealed record AppDatabase(string Name, string Id, bool ReadOnly);
public sealed record AppPlacement(IReadOnlyList<string> Regions, string PrimaryRegion);
public sealed record AppRelease(string Version, DateTimeOffset CreatedAt, int Bytes, AppDatabase? Database = null, AppPlacement? Placement = null);

public sealed record HostedAppInfo(
    string ProjectId,
    string Name,
    string Url,
    string Version,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<AppRelease> Releases);

public sealed record HostedAppList(IReadOnlyList<HostedAppInfo> Items);

public sealed record DeployAppRequest(byte[] Component, string? ExpectedVersion = null, string? Database = null, bool ReadOnly = false, bool CreateOnly = false, AppPlacement? Placement = null)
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

    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder,
        (nameof(Component), Component is null ? null : SdkRedaction.Redacted),
        (nameof(ExpectedVersion), ExpectedVersion),
        (nameof(Database), Database),
        (nameof(ReadOnly), ReadOnly),
        (nameof(CreateOnly), CreateOnly),
        (nameof(Placement), Placement));
}

public sealed record RollbackAppRequest(string? Version = null, string? ExpectedVersion = null);

public sealed record InvokeAppRequest(string Path, string Body, string? ExpectedVersion = null)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder,
        (nameof(Path), Path),
        (nameof(Body), SdkRedaction.Secret(Body)),
        (nameof(ExpectedVersion), ExpectedVersion));
}

public sealed record InvokeAppResponse(int Status, string Body, string Format, string Version)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder,
        (nameof(Status), Status),
        (nameof(Body), SdkRedaction.Secret(Body)),
        (nameof(Format), Format),
        (nameof(Version), Version));
}

public readonly union ListAppsOutcome(HostedAppList, ApiFailure) : ISdkOutcome<ListAppsOutcome>
{
    static ListAppsOutcome ISdkOutcome<ListAppsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union GetAppOutcome(HostedAppInfo, ApiFailure) : ISdkOutcome<GetAppOutcome>
{
    static GetAppOutcome ISdkOutcome<GetAppOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union DeployAppOutcome(HostedAppInfo, ApiFailure) : ISdkOutcome<DeployAppOutcome>
{
    static DeployAppOutcome ISdkOutcome<DeployAppOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union RollbackAppOutcome(HostedAppInfo, ApiFailure) : ISdkOutcome<RollbackAppOutcome>
{
    static RollbackAppOutcome ISdkOutcome<RollbackAppOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union InvokeAppOutcome(InvokeAppResponse, ApiFailure) : ISdkOutcome<InvokeAppOutcome>
{
    static InvokeAppOutcome ISdkOutcome<InvokeAppOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union DeleteAppOutcome(DeletedResponse, ApiFailure) : ISdkOutcome<DeleteAppOutcome>
{
    static DeleteAppOutcome ISdkOutcome<DeleteAppOutcome>.FromFailure(ApiFailure failure) => failure;
}
