using System.Text.Json;
using System.Text.Json.Serialization;

namespace TerraScale;

public sealed record SetAppPinRequest(string Version, string? Reason = null);

public sealed record AppPinInfo(
    string ProjectId,
    string App,
    string TenantId,
    string Version,
    DateTimeOffset PinnedAt,
    int PinnedCount,
    int MaxPins = 200,
    string? Reason = null,
    string? SetBy = null);

public sealed record AppPinListItem(
    string TenantId,
    string? ExternalId,
    string? Name,
    string Version,
    string? SetBy,
    DateTimeOffset PinnedAt,
    string? Reason = null);

public sealed record AppPinListResponse(
    string ProjectId,
    string App,
    IReadOnlyList<AppPinListItem> Items,
    string? NextCursor,
    int PinnedCount,
    int MaxPins = 200);

public sealed record DeletedAppPinResponse(
    string ProjectId,
    string App,
    string TenantId,
    bool Deleted,
    int PinnedCount);

public sealed record AppLocalizedText(
    [property: JsonPropertyName("pt-BR")] string PtBr,
    [property: JsonPropertyName("en")] string En);

public sealed record AppMenuEntry(
    string Id,
    string Path,
    string? Icon,
    int Order,
    AppLocalizedText Label,
    string? Permission);

public sealed record AppPermissionEntry(string Id, AppLocalizedText Label);

public sealed record AppToolEntry(
    string Name,
    string Export,
    AppLocalizedText Description,
    JsonElement Input,
    string? Permission,
    bool Untrusted = true);

public sealed record AppRegistryTenant(string Id, string ExternalId, string? Slug);

public sealed record AppRegistryEntry(
    string App,
    string Mount,
    string Version,
    string Url,
    IReadOnlyList<AppMenuEntry> Menu,
    IReadOnlyList<AppPermissionEntry> Permissions,
    IReadOnlyList<AppToolEntry> Tools,
    bool Untrusted = true);

public sealed record AppRegistryResponse(
    string ProjectId,
    AppRegistryTenant? Tenant,
    string PermissionsNote,
    string TrustNote,
    bool Untrusted,
    IReadOnlyList<AppRegistryEntry> Apps);

public sealed record SharedAssetBundleVersion(
    string Version,
    string ShortVersion,
    DateTimeOffset CreatedAt,
    string AssetIndexSha256,
    int AssetCount,
    long AssetBytes);

public sealed record SharedAssetBundleInfo(
    string ProjectId,
    string Name,
    string Version,
    string ShortVersion,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<SharedAssetBundleVersion> Versions,
    IReadOnlyList<string> MountedBy);

public sealed record SharedAssetBundleList(IReadOnlyList<SharedAssetBundleInfo> Items);

public sealed record SharedAssetListResponse(
    string Bundle,
    string Version,
    string ShortVersion,
    int Total,
    IReadOnlyList<AppAssetEntry> Items,
    string? NextCursor);

public sealed record CreateSharedAssetVersionRequest(
    IReadOnlyList<AppAssetEntry> Assets,
    string? ExpectedVersion = null,
    bool CreateOnly = false);

public sealed record RollbackSharedAssetBundleRequest(
    string? Version = null,
    string? ExpectedVersion = null);

public sealed record DeletedSharedAssetBundleResponse(
    string Id,
    string Name,
    int BlobsDeleted);

public readonly union AppPinOutcome(AppPinInfo, ApiFailure) : ISdkOutcome<AppPinOutcome>
{
    static AppPinOutcome ISdkOutcome<AppPinOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union AppPinListOutcome(AppPinListResponse, ApiFailure) : ISdkOutcome<AppPinListOutcome>
{
    static AppPinListOutcome ISdkOutcome<AppPinListOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union DeleteAppPinOutcome(DeletedAppPinResponse, ApiFailure) : ISdkOutcome<DeleteAppPinOutcome>
{
    static DeleteAppPinOutcome ISdkOutcome<DeleteAppPinOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union AppRegistryOutcome(AppRegistryResponse, ApiFailure) : ISdkOutcome<AppRegistryOutcome>
{
    static AppRegistryOutcome ISdkOutcome<AppRegistryOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union SharedAssetBundleListOutcome(SharedAssetBundleList, ApiFailure) : ISdkOutcome<SharedAssetBundleListOutcome>
{
    static SharedAssetBundleListOutcome ISdkOutcome<SharedAssetBundleListOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union SharedAssetBundleOutcome(SharedAssetBundleInfo, ApiFailure) : ISdkOutcome<SharedAssetBundleOutcome>
{
    static SharedAssetBundleOutcome ISdkOutcome<SharedAssetBundleOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union SharedAssetListOutcome(SharedAssetListResponse, ApiFailure) : ISdkOutcome<SharedAssetListOutcome>
{
    static SharedAssetListOutcome ISdkOutcome<SharedAssetListOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union DeleteSharedAssetBundleOutcome(DeletedSharedAssetBundleResponse, ApiFailure) : ISdkOutcome<DeleteSharedAssetBundleOutcome>
{
    static DeleteSharedAssetBundleOutcome ISdkOutcome<DeleteSharedAssetBundleOutcome>.FromFailure(ApiFailure failure) => failure;
}
