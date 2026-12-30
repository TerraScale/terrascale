using System.Globalization;
using System.Runtime.InteropServices;

namespace TerraScale;

public sealed partial class AppsClient
{
    public Task<AppPinListOutcome> ListPinsAsync(
        string projectId,
        string app,
        string? cursor = null,
        int? limit = null,
        CancellationToken cancellationToken = default)
    {
        if (limit is { } count)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(count, 200);
        }

        return _transport.GetAsync<AppPinListResponse, AppPinListOutcome>(
            SdkPath.WithQuery(
                $"{AppPath(projectId, app)}/pins",
                ("cursor", cursor),
                ("limit", limit?.ToString(CultureInfo.InvariantCulture))),
            SdkWireJsonContext.Default.AppPinListResponse,
            static body => body,
            cancellationToken);
    }

    public Task<AppPinOutcome> GetPinAsync(
        string projectId,
        string app,
        string tenantId,
        CancellationToken cancellationToken = default) =>
        _transport.GetAsync<AppPinInfo, AppPinOutcome>(
            PinPath(projectId, app, tenantId),
            SdkWireJsonContext.Default.AppPinInfo,
            static body => body,
            cancellationToken);

    public Task<AppPinOutcome> SetPinAsync(
        string projectId,
        string app,
        string tenantId,
        string version,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        return _transport.SendBodyAsync<SetAppPinRequest, AppPinInfo, AppPinOutcome>(
            HttpMethod.Put,
            PinPath(projectId, app, tenantId),
            new SetAppPinRequest(version, reason),
            SdkWireJsonContext.Default.SetAppPinRequest,
            SdkWireJsonContext.Default.AppPinInfo,
            static body => body,
            cancellationToken);
    }

    public Task<DeleteAppPinOutcome> DeletePinAsync(
        string projectId,
        string app,
        string tenantId,
        CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<DeletedAppPinResponse, DeleteAppPinOutcome>(
            PinPath(projectId, app, tenantId),
            SdkWireJsonContext.Default.DeletedAppPinResponse,
            static body => body,
            cancellationToken);

    public Task<AppRegistryOutcome> GetRegistryAsync(
        string projectId,
        string? tenant = null,
        string? userId = null,
        CancellationToken cancellationToken = default) =>
        _transport.GetAsync<AppRegistryResponse, AppRegistryOutcome>(
            SdkPath.WithQuery(
                $"{AppsPath(projectId)}/registry",
                ("tenant", tenant),
                ("userId", userId)),
            SdkWireJsonContext.Default.AppRegistryResponse,
            static body => body,
            cancellationToken);

    public Task<SharedAssetBundleListOutcome> ListAssetBundlesAsync(
        string projectId,
        CancellationToken cancellationToken = default) =>
        _transport.GetAsync<SharedAssetBundleList, SharedAssetBundleListOutcome>(
            AssetBundlesPath(projectId),
            SdkWireJsonContext.Default.SharedAssetBundleList,
            static body => body,
            cancellationToken);

    public Task<SharedAssetBundleOutcome> GetAssetBundleAsync(
        string projectId,
        string bundle,
        CancellationToken cancellationToken = default) =>
        _transport.GetAsync<SharedAssetBundleInfo, SharedAssetBundleOutcome>(
            AssetBundlePath(projectId, bundle),
            SdkWireJsonContext.Default.SharedAssetBundleInfo,
            static body => body,
            cancellationToken);

    public Task<SharedAssetListOutcome> ListAssetBundleAssetsAsync(
        string projectId,
        string bundle,
        string? version = null,
        string? prefix = null,
        int limit = 100,
        string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 1000);
        return _transport.GetAsync<SharedAssetListResponse, SharedAssetListOutcome>(
            SdkPath.WithQuery(
                $"{AssetBundlePath(projectId, bundle)}/assets",
                ("version", version),
                ("prefix", prefix),
                ("limit", limit.ToString(CultureInfo.InvariantCulture)),
                ("cursor", cursor)),
            SdkWireJsonContext.Default.SharedAssetListResponse,
            static body => body,
            cancellationToken);
    }

    public Task<MissingBlobsOutcome> MissingAssetBundleBlobsAsync(
        string projectId,
        string bundle,
        IReadOnlyList<string> digests,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(digests);
        return _transport.SendBodyAsync<MissingBlobsRequest, MissingBlobsResponse, MissingBlobsOutcome>(
            HttpMethod.Post,
            $"{AssetBundlePath(projectId, bundle)}/blobs/missing",
            new MissingBlobsRequest(digests),
            SdkWireJsonContext.Default.MissingBlobsRequest,
            SdkWireJsonContext.Default.MissingBlobsResponse,
            static body => body,
            cancellationToken);
    }

    public Task<UploadAppBlobOutcome> UploadAssetBundleBlobAsync(
        string projectId,
        string bundle,
        string sha256,
        Stream content,
        long? decodedBytes = null,
        bool compress = true,
        IProgress<AppBlobUploadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (!IsValidDigest(sha256))
        {
            return Task.FromResult<UploadAppBlobOutcome>(
                (ApiFailure)new ValidationFailed(ApiErrorCodes.ValidationError, "Blob digest must be a 64-character lowercase SHA-256 hex string."));
        }

        var totalBytes = decodedBytes ?? (content.CanSeek ? content.Length - content.Position : null);
        var body = new BlobUploadContent(sha256, content, totalBytes, compress, progress);
        return _transport.SendJsonAsync<AppBlobInfo, UploadAppBlobOutcome>(
            HttpMethod.Put,
            $"{AssetBundlePath(projectId, bundle)}/blobs/{SdkPath.Segment(sha256)}",
            body,
            SdkWireJsonContext.Default.AppBlobInfo,
            static info => info,
            cancellationToken);
    }

    public async Task<UploadAppBlobOutcome> UploadAssetBundleBlobAsync(
        string projectId,
        string bundle,
        string sha256,
        ReadOnlyMemory<byte> content,
        bool compress = true,
        IProgress<AppBlobUploadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        MemoryStream stream = MemoryMarshal.TryGetArray(content, out var segment) && segment.Array is not null
            ? new MemoryStream(segment.Array, segment.Offset, segment.Count, writable: false)
            : new MemoryStream(content.ToArray(), writable: false);
        await using (stream.ConfigureAwait(false))
        {
            return await UploadAssetBundleBlobAsync(projectId, bundle, sha256, stream, content.Length, compress, progress, cancellationToken).ConfigureAwait(false);
        }
    }

    public Task<SharedAssetBundleOutcome> CreateAssetBundleVersionAsync(
        string projectId,
        string bundle,
        CreateSharedAssetVersionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<CreateSharedAssetVersionRequest, SharedAssetBundleInfo, SharedAssetBundleOutcome>(
            HttpMethod.Post,
            $"{AssetBundlePath(projectId, bundle)}/versions",
            request,
            SdkWireJsonContext.Default.CreateSharedAssetVersionRequest,
            SdkWireJsonContext.Default.SharedAssetBundleInfo,
            static body => body,
            cancellationToken);
    }

    public Task<SharedAssetBundleOutcome> RollbackAssetBundleAsync(
        string projectId,
        string bundle,
        RollbackSharedAssetBundleRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<RollbackSharedAssetBundleRequest, SharedAssetBundleInfo, SharedAssetBundleOutcome>(
            HttpMethod.Post,
            $"{AssetBundlePath(projectId, bundle)}/rollback",
            request,
            SdkWireJsonContext.Default.RollbackSharedAssetBundleRequest,
            SdkWireJsonContext.Default.SharedAssetBundleInfo,
            static body => body,
            cancellationToken);
    }

    public Task<DeleteSharedAssetBundleOutcome> DeleteAssetBundleAsync(
        string projectId,
        string bundle,
        CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<DeletedSharedAssetBundleResponse, DeleteSharedAssetBundleOutcome>(
            AssetBundlePath(projectId, bundle),
            SdkWireJsonContext.Default.DeletedSharedAssetBundleResponse,
            static body => body,
            cancellationToken);

    public async Task<SharedAssetBundleOutcome> DeployAssetBundleAsync(
        string projectId,
        string bundle,
        string directory,
        AppDeployOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        options ??= new AppDeployOptions();
        var root = Path.GetFullPath(directory);
        if (!Directory.Exists(root))
        {
            return InvalidDeploy($"Directory '{directory}' does not exist.");
        }

        var progress = options.Progress;
        var uploads = new Dictionary<string, LocalBlob>(StringComparer.Ordinal);
        var assets = new List<AppAssetEntry>();
        var scanned = await HashDirectoryAssetsAsync(root, root, options.Compress, uploads, assets, progress, cancellationToken).ConfigureAwait(false);
        if (scanned is { } scanFailure)
        {
            return scanFailure;
        }

        assets.Sort(static (left, right) => string.CompareOrdinal(left.Path, right.Path));

        var missing = await FindMissingAsync(
            uploads.Keys.ToArray(),
            (batch, ct) => MissingAssetBundleBlobsAsync(projectId, bundle, batch, ct),
            progress,
            cancellationToken).ConfigureAwait(false);
        if (missing.Failure is { } missingFailure)
        {
            return missingFailure;
        }

        var uploadFailure = await UploadMissingAsync(
            missing.Missing,
            uploads,
            options,
            (blob, stream, ct) => UploadAssetBundleBlobAsync(projectId, bundle, blob.Sha256, stream, blob.Bytes, blob.Compress, progress: null, ct),
            progress,
            cancellationToken).ConfigureAwait(false);
        if (uploadFailure is { } fail)
        {
            return fail;
        }

        long totalBytes = 0;
        foreach (var digest in missing.Missing)
        {
            totalBytes += uploads[digest].Bytes;
        }

        progress?.Report(new AppDeployProgress(AppDeployStage.Activating, missing.Missing.Count, missing.Missing.Count, totalBytes, totalBytes));
        var created = await CreateAssetBundleVersionAsync(
            projectId,
            bundle,
            new CreateSharedAssetVersionRequest(assets, options.ExpectedVersion, options.CreateOnly),
            cancellationToken).ConfigureAwait(false);
        return created switch
        {
            SharedAssetBundleInfo info => ReportBundleDone(info, missing.Missing.Count, totalBytes, progress),
            ApiFailure failure => failure,
        };
    }

    private static SharedAssetBundleOutcome ReportBundleDone(
        SharedAssetBundleInfo info,
        int blobsCount,
        long totalBytes,
        IProgress<AppDeployProgress>? progress)
    {
        progress?.Report(new AppDeployProgress(AppDeployStage.Done, blobsCount, blobsCount, totalBytes, totalBytes));
        return info;
    }

    private static string PinPath(string projectId, string app, string tenantId) =>
        $"{AppPath(projectId, app)}/pins/{SdkPath.Segment(tenantId)}";

    private static string AssetBundlesPath(string projectId) =>
        $"{ProjectsClient.ProjectPath(projectId)}/asset-bundles";

    private static string AssetBundlePath(string projectId, string bundle) =>
        $"{AssetBundlesPath(projectId)}/{SdkPath.Segment(bundle)}";
}
