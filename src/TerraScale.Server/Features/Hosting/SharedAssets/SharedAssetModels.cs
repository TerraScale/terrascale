using System.Buffers;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.SharedAssets;

public static class SharedAssetLimits
{
    public const int MaxVersions = 10;
    public const int MaxAssets = AppPlatformLimits.MaxAssets;
    public const long MaxBundleBytes = AppPlatformLimits.MaxAssetBundleBytes;
    public const int ShortVersionLength = 16;
    public const int MaxBundlesPerProject = 1000;
}

internal static class SharedAssetAuditActions
{
    internal const string Deployed = "asset_bundle.deployed";
    internal const string RolledBack = "asset_bundle.rolled_back";
    internal const string Deleted = "asset_bundle.deleted";
    internal const string Target = "asset_bundle";
}

public sealed record SharedAssetBundleKey(string ProjectId, string Name)
{
    public string Id => $"{ProjectId}_{Name}";
}

public sealed record SharedAssetVersionRecord(
    string Version,
    DateTimeOffset CreatedAt,
    string AssetIndexSha256,
    int AssetCount,
    long AssetBytes)
{
    public string ShortVersion => Version[..SharedAssetLimits.ShortVersionLength];
}

public sealed record SharedAssetBundleRecord(
    SharedAssetBundleKey Key,
    IReadOnlyList<SharedAssetVersionRecord> Versions,
    DateTimeOffset UpdatedAt)
{
    public string Version => Versions[0].Version;
    public string ShortVersion => Versions[0].ShortVersion;
}

public sealed record SharedAssetBundleRecords(IReadOnlyList<SharedAssetBundleRecord> Items);

public sealed record SharedAssetVersionInfo(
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
    IReadOnlyList<SharedAssetVersionInfo> Versions,
    IReadOnlyList<string> MountedBy);

public sealed record SharedAssetBundleList(IReadOnlyList<SharedAssetBundleInfo> Items);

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

public sealed record SharedAssetListResponse(
    string Bundle,
    string Version,
    string ShortVersion,
    int Total,
    IReadOnlyList<AppAssetEntry> Items,
    string? NextCursor);

public sealed record SharedAssetSweepResult(
    int BundlesChecked,
    int BlobsDeleted,
    int Failed);

public readonly union SharedAssetBundleRecordResult(SharedAssetBundleRecord, HostingError);
public readonly union SharedAssetBundleRecordsResult(SharedAssetBundleRecords, HostingError);
public readonly union SharedAssetBundleInfoResult(SharedAssetBundleInfo, HostingError);
public readonly union SharedAssetBundleListResult(SharedAssetBundleList, HostingError);
public readonly union DeletedSharedAssetBundleResult(DeletedSharedAssetBundleResponse, HostingError);

public static class SharedAssetErrors
{
    public static HostingError Invalid(string message) =>
        new(StatusCodes.Status400BadRequest, "invalid_asset_bundle", message);

    public static HostingError NotFound() =>
        new(StatusCodes.Status404NotFound, "asset_bundle_not_found", "The asset bundle was not found.");

    public static HostingError VersionNotFound() =>
        new(StatusCodes.Status404NotFound, "asset_bundle_version_not_found", "The asset bundle version was not found.");

    public static HostingError BlobMissing(string message) =>
        new(StatusCodes.Status404NotFound, "asset_blob_missing", message);

    public static HostingError Conflict() =>
        new(StatusCodes.Status409Conflict, "asset_bundle_conflict", "The asset bundle changed. Refresh and try again.");

    public static HostingError NoPreviousVersion() =>
        new(StatusCodes.Status409Conflict, "no_previous_version", "The asset bundle has no previous version to roll back to.");

    public static HostingError InUse(string bundleName, IReadOnlyList<string> apps) =>
        new(StatusCodes.Status409Conflict, "asset_bundle_in_use", $"Asset bundle '{bundleName}' is mounted by active app(s): {string.Join(", ", apps)}.");

    public static HostingError Storage() =>
        new(StatusCodes.Status503ServiceUnavailable, "asset_bundle_storage_unavailable", "Asset bundle storage is unavailable.");
}

public static class SharedAssetDigest
{
    private static readonly SearchValues<char> LowerHexChars = SearchValues.Create("0123456789abcdef");

    private static readonly JsonWriterOptions CanonicalOptions = new()
    {
        Indented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string ShortVersion(string fullVersion) =>
        fullVersion[..SharedAssetLimits.ShortVersionLength];

    public static bool IsShortVersion(string? value) =>
        value is { Length: SharedAssetLimits.ShortVersionLength }
        && !value.AsSpan().ContainsAnyExcept(LowerHexChars);

    public static bool IsShortOrFullVersion(string? value) =>
        IsShortVersion(value) || AppOrigins.IsValidVersion(value);

    public static bool MatchesVersion(string fullVersion, string shortOrFull) =>
        shortOrFull.Length == SharedAssetLimits.ShortVersionLength
            ? fullVersion.StartsWith(shortOrFull, StringComparison.Ordinal)
            : string.Equals(fullVersion, shortOrFull, StringComparison.Ordinal);

    public static string ComputeVersion(IReadOnlyList<AppAssetEntry> sortedAssets)
    {
        ArgumentNullException.ThrowIfNull(sortedAssets);
        var buffer = new ArrayBufferWriter<byte>(512);
        using (var writer = new Utf8JsonWriter(buffer, CanonicalOptions))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("assets");
            writer.WriteStartArray();
            for (var i = 0; i < sortedAssets.Count; i++)
            {
                var asset = sortedAssets[i];
                writer.WriteStartObject();
                writer.WriteNumber("bytes", asset.Bytes);
                writer.WriteString("contentType", asset.ContentType);
                writer.WriteString("path", asset.Path);
                writer.WriteString("sha256", asset.Sha256);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Convert.ToHexStringLower(SHA256.HashData(buffer.WrittenSpan));
    }

    internal static bool IsValidBundlePath(string? path)
    {
        if (string.IsNullOrEmpty(path) || path[0] != '/' || path.Length == 1 || path[^1] == '/')
        {
            return false;
        }

        return !path.Contains("//", StringComparison.Ordinal)
            && !path.Contains('\\')
            && !path.Contains('?')
            && !path.Contains('#')
            && !path.Contains("..", StringComparison.Ordinal);
    }

    internal static SharedAssetBundleInfo ToInfo(SharedAssetBundleRecord record, IReadOnlyList<string> mountedBy)
    {
        var versions = new SharedAssetVersionInfo[record.Versions.Count];
        for (var i = 0; i < record.Versions.Count; i++)
        {
            var v = record.Versions[i];
            versions[i] = new SharedAssetVersionInfo(
                v.Version,
                v.ShortVersion,
                v.CreatedAt,
                v.AssetIndexSha256,
                v.AssetCount,
                v.AssetBytes);
        }

        return new SharedAssetBundleInfo(
            record.Key.ProjectId,
            record.Key.Name,
            record.Version,
            record.ShortVersion,
            record.UpdatedAt,
            versions,
            mountedBy);
    }
}
