using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace TerraScale;

public sealed partial class AppsClient
{
    private const int MaxModuleBytes = 64 * 1024 * 1024;
    private static readonly byte[] CoreWasmMagic = [0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00];

    public Task<MissingBlobsOutcome> MissingBlobsAsync(
        string projectId,
        string app,
        IReadOnlyList<string> digests,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(digests);
        return _transport.SendBodyAsync<MissingBlobsRequest, MissingBlobsResponse, MissingBlobsOutcome>(
            HttpMethod.Post,
            $"{AppPath(projectId, app)}/blobs/missing",
            new MissingBlobsRequest(digests),
            SdkWireJsonContext.Default.MissingBlobsRequest,
            SdkWireJsonContext.Default.MissingBlobsResponse,
            static body => body,
            cancellationToken);
    }

    public Task<UploadAppBlobOutcome> UploadBlobAsync(
        string projectId,
        string app,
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
            $"{AppPath(projectId, app)}/blobs/{SdkPath.Segment(sha256)}",
            body,
            SdkWireJsonContext.Default.AppBlobInfo,
            static info => info,
            cancellationToken);
    }

    public async Task<UploadAppBlobOutcome> UploadBlobAsync(
        string projectId,
        string app,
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
            return await UploadBlobAsync(projectId, app, sha256, stream, content.Length, compress, progress, cancellationToken).ConfigureAwait(false);
        }
    }

    public Task<CreateAppReleaseOutcome> CreateReleaseAsync(
        string projectId,
        string app,
        CreateAppReleaseRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<CreateAppReleaseRequest, HostedReleaseAppInfo, CreateAppReleaseOutcome>(
            HttpMethod.Post,
            $"{AppPath(projectId, app)}/releases",
            request,
            SdkWireJsonContext.Default.CreateAppReleaseRequest,
            SdkWireJsonContext.Default.HostedReleaseAppInfo,
            static body => body,
            cancellationToken);
    }

    public async Task<DeployReleaseOutcome> DeployAsync(
        string projectId,
        string app,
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

        var manifestFile = options.ManifestPath is { Length: > 0 } customManifest
            ? Path.GetFullPath(customManifest)
            : Path.Combine(root, "terrascale.app.json");
        if (!File.Exists(manifestFile))
        {
            return InvalidDeploy($"Manifest file '{manifestFile}' was not found.");
        }

        JsonDocument manifestDoc;
        try
        {
            await using var manifestStream = File.OpenRead(manifestFile);
            manifestDoc = await JsonDocument.ParseAsync(manifestStream, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return InvalidDeploy($"Could not read manifest '{manifestFile}': {ex.Message}");
        }

        using (manifestDoc)
        {
            var manifestRoot = manifestDoc.RootElement;
            if (manifestRoot.ValueKind != JsonValueKind.Object)
            {
                return InvalidDeploy("Manifest root must be a JSON object.");
            }

            if (!TryResolveModule(root, manifestRoot, options.ModulePath, out var moduleFile, out var moduleError))
            {
                return InvalidDeploy(moduleError);
            }

            if (!TryResolveAssetsDir(root, manifestRoot, options.AssetsDirectory, out var assetsDir, out var assetsError))
            {
                return InvalidDeploy(assetsError);
            }

            var progress = options.Progress;
            progress?.Report(new AppDeployProgress(AppDeployStage.Hashing, 0, 0, 0, 0, Path.GetFileName(moduleFile)));

            var moduleCheck = await HashAndValidateModuleAsync(moduleFile, cancellationToken).ConfigureAwait(false);
            if (moduleCheck.Failure is { } moduleFailure)
            {
                return moduleFailure;
            }

            var uploads = new Dictionary<string, LocalBlob>(StringComparer.Ordinal)
            {
                [moduleCheck.Sha256] = new(moduleCheck.Sha256, moduleFile, moduleCheck.Bytes, options.Compress ?? true, Path.GetFileName(moduleFile)),
            };
            var assets = new List<AppAssetEntry>();

            if (assetsDir is not null)
            {
                var scanned = await HashDirectoryAssetsAsync(root, assetsDir, options.Compress, uploads, assets, progress, cancellationToken).ConfigureAwait(false);
                if (scanned is { } assetFailure)
                {
                    return assetFailure;
                }
            }

            assets.Sort(static (left, right) => string.CompareOrdinal(left.Path, right.Path));

            var missing = await FindMissingAsync(
                uploads.Keys.ToArray(),
                (batch, ct) => MissingBlobsAsync(projectId, app, batch, ct),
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
                (blob, stream, ct) => UploadBlobAsync(projectId, app, blob.Sha256, stream, blob.Bytes, blob.Compress, progress: null, ct),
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
            var createRequest = new CreateAppReleaseRequest(
                manifestRoot.Clone(),
                moduleCheck.Sha256,
                assets,
                options.ExpectedVersion,
                options.CreateOnly);

            var released = await CreateReleaseAsync(projectId, app, createRequest, cancellationToken).ConfigureAwait(false);
            return ToDeployOutcome(released, missing.Missing.Count, totalBytes, progress);
        }
    }

    private static DeployReleaseOutcome ToDeployOutcome(
        CreateAppReleaseOutcome outcome,
        int blobsCount,
        long totalBytes,
        IProgress<AppDeployProgress>? progress) => outcome switch
    {
        HostedReleaseAppInfo info => ReportDone(info, blobsCount, totalBytes, progress),
        ApiFailure failure => failure,
    };

    private static DeployReleaseOutcome ReportDone(
        HostedReleaseAppInfo info,
        int blobsCount,
        long totalBytes,
        IProgress<AppDeployProgress>? progress)
    {
        progress?.Report(new AppDeployProgress(AppDeployStage.Done, blobsCount, blobsCount, totalBytes, totalBytes));
        return info;
    }

    private static async Task<(string Sha256, long Bytes, ApiFailure? Failure)> HashAndValidateModuleAsync(
        string moduleFile,
        CancellationToken cancellationToken)
    {
        try
        {
            var info = new FileInfo(moduleFile);
            if (!info.Exists)
            {
                return (string.Empty, 0, InvalidDeploy($"Module file '{moduleFile}' was not found."));
            }

            if (info.Length is < 8 or > MaxModuleBytes)
            {
                return (string.Empty, 0, InvalidDeploy($"WebAssembly module must be between 8 and {MaxModuleBytes} bytes."));
            }

            await using var stream = new FileStream(moduleFile, FileMode.Open, FileAccess.Read, FileShare.Read, UploadChunkBytes, useAsync: true);
            var header = new byte[8];
            var read = await stream.ReadAtLeastAsync(header, 8, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
            if (read < 8 || !header.AsSpan().SequenceEqual(CoreWasmMagic))
            {
                return (string.Empty, 0, InvalidDeploy("Module must be a core WebAssembly module (magic 00 61 73 6d 01 00 00 00). Components are not supported."));
            }

            stream.Position = 0;
            var digest = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
            return (Convert.ToHexStringLower(digest), info.Length, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (string.Empty, 0, InvalidDeploy($"Could not read module '{moduleFile}': {ex.Message}"));
        }
    }

    private static bool TryResolveModule(
        string root,
        JsonElement manifest,
        string? overridePath,
        out string moduleFile,
        out string error)
    {
        moduleFile = string.Empty;
        error = string.Empty;
        var rootPrefix = EnsureTrailingSeparator(root);
        if (overridePath is { Length: > 0 })
        {
            moduleFile = Path.GetFullPath(overridePath);
            if (!File.Exists(moduleFile))
            {
                error = $"Module file '{moduleFile}' was not found.";
                return false;
            }
            return true;
        }

        if (!manifest.TryGetProperty("component", out var comp) || comp.ValueKind != JsonValueKind.String || comp.GetString() is not { Length: > 0 } rel)
        {
            error = "Manifest must specify a string 'component' path (or supply AppDeployOptions.ModulePath).";
            return false;
        }

        var candidate = Path.GetFullPath(Path.Combine(root, rel));
        if (!IsInsideRoot(candidate, rootPrefix))
        {
            error = $"Manifest component path '{rel}' escapes the app directory.";
            return false;
        }

        moduleFile = candidate;
        return true;
    }

    private static bool TryResolveAssetsDir(
        string root,
        JsonElement manifest,
        string? overrideDir,
        out string? assetsDir,
        out string error)
    {
        assetsDir = null;
        error = string.Empty;
        var rootPrefix = EnsureTrailingSeparator(root);
        if (overrideDir is { Length: > 0 })
        {
            var resolved = Path.GetFullPath(overrideDir);
            if (!Directory.Exists(resolved))
            {
                error = $"Assets directory '{resolved}' was not found.";
                return false;
            }
            assetsDir = resolved;
            return true;
        }

        if (!manifest.TryGetProperty("assets", out var assetsEl) || assetsEl.ValueKind != JsonValueKind.Object)
        {
            return true;
        }

        if (!assetsEl.TryGetProperty("directory", out var dirEl) || dirEl.ValueKind != JsonValueKind.String || dirEl.GetString() is not { Length: > 0 } rel)
        {
            return true;
        }

        var candidate = Path.GetFullPath(Path.Combine(root, rel));
        if (!IsInsideRoot(candidate, rootPrefix))
        {
            error = $"Manifest assets directory '{rel}' escapes the app directory.";
            return false;
        }

        if (!Directory.Exists(candidate))
        {
            error = $"Assets directory '{candidate}' was not found.";
            return false;
        }

        assetsDir = candidate;
        return true;
    }
}
