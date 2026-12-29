using System.Diagnostics;
using System.Text.Json;
using TerraScale;
using HostingError = TerraScale.Hosting.HostingError;
using HostingOrigins = TerraScale.Hosting.AppOrigins;

namespace TerraScale.Cli.Apps;

internal sealed record AppDeployTimings(
    double BuildMs,
    double ValidateMs,
    double AssetsMs,
    double CheckMs,
    double UploadMs,
    double SymbolsMs,
    double ActivateMs,
    double TotalMs);

internal sealed record AppDeploySummary(
    HostedReleaseAppInfo App,
    int BlobsTotal,
    int BlobsUploaded,
    long BytesUploaded,
    long ModuleBytes,
    int AssetCount,
    long AssetBytes,
    AppDeployTimings Timings);

internal sealed record AppDeployFailure(string Message, string Code, int ExitCode, string? RequestId = null, bool BuildFailed = false);

internal readonly union AppDeployResult(AppDeploySummary, AppDeployFailure);

internal sealed record AppDeployRequest(
    string Directory,
    string? AppNameOverride,
    string? WasmOverride,
    string? ExpectedVersion,
    bool CreateOnly,
    bool NoBuild,
    bool StreamBuildOutput,
    bool ShowProgress,
    Uri? Endpoint = null,
    string? Token = null,
    bool Development = false,
    AppKotlinCompiler? Compiler = null);

internal sealed record PreparedAppUpload(
    LoadedAppProject Project,
    string AppName,
    AppModuleArtifact Module,
    IReadOnlyList<AppAssetEntry> Assets,
    int BlobsTotal,
    int BlobsUploaded,
    long BytesUploaded,
    long AssetBytes,
    double BuildMs,
    double ValidateMs,
    double AssetsMs,
    double CheckMs,
    double UploadMs,
    long TotalStarted,
    string? OriginalModulePath = null,
    string? SymbolPath = null,
    string? WorkDir = null) : IDisposable
{
    public void Dispose()
    {
        if (string.IsNullOrEmpty(WorkDir))
        {
            return;
        }

        try
        {
            if (Directory.Exists(WorkDir))
            {
                Directory.Delete(WorkDir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }
}

internal readonly union PreparedAppUploadResult(PreparedAppUpload, AppDeployFailure);

internal static class AppDeployCommand
{
    internal static readonly TerraScaleRequestOptions ReleaseOptions = new() { Timeout = TimeSpan.FromMinutes(3) };

    internal static async ValueTask<PreparedAppUploadResult> PrepareAndUploadAsync(
        AppsClient apps,
        string projectId,
        AppDeployRequest options,
        CancellationToken ct)
    {
        var totalStarted = Stopwatch.GetTimestamp();
        double buildMs = 0;

        var preLoad = await AppProjectLoader.LoadAsync(options.Directory, requireComponent: options.WasmOverride is null, ct).ConfigureAwait(false);
        var project = preLoad switch
        {
            LoadedAppProject loaded => loaded,
            HostingError => (LoadedAppProject?)null,
        };
        if (project is null)
        {
            var err = preLoad switch
            {
                HostingError e => e,
                LoadedAppProject => HostingError.Invalid("Invalid project."),
            };
            return new AppDeployFailure(err.Message, err.Code, AppExitCodes.Usage);
        }

        var buildCommand = options.Development ? project.DevConfig.DevBuild : project.DevConfig.Build;
        if (!options.NoBuild && !string.IsNullOrWhiteSpace(buildCommand))
        {
            if (options.ShowProgress)
            {
                Console.Error.WriteLine(AppAnsi.Dim($"compile  {buildCommand}", error: true));
            }

            var buildResult = options.Compiler is { } compiler && buildCommand == AppKotlinCompiler.Command
                ? await compiler.BuildAsync(ct).ConfigureAwait(false)
                : await AppBuildRunner.RunAsync(project.Directory, buildCommand, options.StreamBuildOutput, ct).ConfigureAwait(false);
            buildMs = buildResult.Elapsed.TotalMilliseconds;
            if (buildResult.ExitCode != 0)
            {
                var detail = string.IsNullOrWhiteSpace(buildResult.Output)
                    ? $"Build command exited with code {buildResult.ExitCode}."
                    : $"Build failed (exit {buildResult.ExitCode}):\n{buildResult.Output}";
                return new AppDeployFailure(detail, "build_failed", AppExitCodes.Error, BuildFailed: true);
            }
        }

        var validateStarted = Stopwatch.GetTimestamp();
        var reloaded = await AppProjectLoader.LoadAsync(options.Directory, requireComponent: options.WasmOverride is null, ct).ConfigureAwait(false);
        if (reloaded is HostingError reloadErr)
        {
            return new AppDeployFailure(reloadErr.Message, reloadErr.Code, AppExitCodes.Usage);
        }

        project = reloaded switch
        {
            LoadedAppProject p => p,
            HostingError => project,
        };

        var appName = options.AppNameOverride ?? project.Manifest.Name;
        if (!HostingOrigins.IsValidName(appName))
        {
            return new AppDeployFailure(
                "App name must be 1 to 32 lowercase ASCII letters, digits or hyphens.",
                "invalid_app",
                AppExitCodes.Usage);
        }

        string modulePath;
        try
        {
            modulePath = options.WasmOverride is not null
                ? Path.GetFullPath(options.WasmOverride)
                : AppProjectLoader.ResolveSafePath(project.Directory, project.ComponentRelativePath!);
        }
        catch (ArgumentException ex)
        {
            return new AppDeployFailure(ex.Message, "invalid_app", AppExitCodes.Usage);
        }

        var moduleCheck = await AppBuildRunner.ValidateModuleAsync(modulePath, ct).ConfigureAwait(false);
        if (moduleCheck is HostingError moduleErr)
        {
            return new AppDeployFailure(moduleErr.Message, moduleErr.Code, AppExitCodes.Usage);
        }

        var module = moduleCheck switch
        {
            AppModuleArtifact artifact => artifact,
            HostingError => throw new InvalidOperationException(),
        };
        var originalModulePath = module.FullPath;
        var stripWorkDir = Path.Combine(Path.GetTempPath(), "terrascale-symbols", $"{appName}-{Guid.NewGuid():N}");
        string? symbolPath = null;
        var strippedOutput = AppSymbolsHook.ExtractAndStripWasm(originalModulePath, stripWorkDir);
        if (strippedOutput is not null)
        {
            symbolPath = strippedOutput.SymbolPath;
            if (!string.Equals(strippedOutput.StrippedPath, originalModulePath, StringComparison.Ordinal))
            {
                var revalidated = await AppBuildRunner.ValidateModuleAsync(strippedOutput.StrippedPath, ct).ConfigureAwait(false);
                if (revalidated is AppModuleArtifact strippedArtifact)
                {
                    if (options.ShowProgress && strippedOutput.OriginalBytes > strippedOutput.StrippedBytes)
                    {
                        var saved = strippedOutput.OriginalBytes - strippedOutput.StrippedBytes;
                        Console.Error.WriteLine(AppAnsi.Dim($"strip    {AppCliOutput.FormatBytes(saved)} debug data extracted to symbol sidecar", error: true));
                    }

                    module = strippedArtifact;
                }
            }
            else if (symbolPath is null)
            {
                AppWasmInspect.SuggestStripIfNeeded(originalModulePath, buildCommand, json: !options.ShowProgress);
            }
        }
        else
        {
            AppWasmInspect.SuggestStripIfNeeded(originalModulePath, buildCommand, json: !options.ShowProgress);
        }

        var validateMs = Stopwatch.GetElapsedTime(validateStarted).TotalMilliseconds;

        var assetsStarted = Stopwatch.GetTimestamp();
        var assetsResult = await AppAssetWalker.WalkAsync(project.Directory, project.Manifest.Assets, ct).ConfigureAwait(false);
        if (assetsResult is HostingError assetsErr)
        {
            return new AppDeployFailure(assetsErr.Message, assetsErr.Code, AppExitCodes.Usage);
        }

        var assets = assetsResult switch
        {
            IReadOnlyList<LocalAppAsset> list => list,
            HostingError => [],
        };
        var assetsMs = Stopwatch.GetElapsedTime(assetsStarted).TotalMilliseconds;

        var blobSources = new Dictionary<string, (string Path, long Bytes, bool Compress)>(StringComparer.Ordinal)
        {
            [module.Sha256] = (module.FullPath, module.Bytes, true),
        };
        long assetBytes = 0;
        var assetEntries = new List<AppAssetEntry>(assets.Count);
        foreach (var asset in assets)
        {
            assetBytes += asset.Entry.Bytes;
            assetEntries.Add(asset.Entry);
            blobSources.TryAdd(asset.Entry.Sha256, (asset.FullPath, asset.Entry.Bytes, AppAssetWalker.IsCompressible(asset.Entry.ContentType)));
        }

        var checkStarted = Stopwatch.GetTimestamp();
        var digests = blobSources.Keys.ToArray();
        var missingOutcome = await apps.MissingBlobsAsync(projectId, appName, digests, ct).ConfigureAwait(false);
        if (missingOutcome is ApiFailure missingFail)
        {
            return FromApiFailure(missingFail, "deploy");
        }

        var missing = missingOutcome switch
        {
            MissingBlobsResponse res => res.Missing,
            ApiFailure => [],
        };
        var checkMs = Stopwatch.GetElapsedTime(checkStarted).TotalMilliseconds;

        var uploadStarted = Stopwatch.GetTimestamp();
        long bytesUploaded = 0;
        var uploadedCount = 0;
        foreach (var digest in missing)
        {
            if (!blobSources.TryGetValue(digest, out var source))
            {
                continue;
            }

            await using var stream = new FileStream(source.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
            var uploadOutcome = await apps.UploadBlobAsync(
                projectId,
                appName,
                digest,
                stream,
                decodedBytes: source.Bytes,
                compress: source.Compress,
                progress: null,
                ct).ConfigureAwait(false);
            if (uploadOutcome is ApiFailure uploadFail)
            {
                return FromApiFailure(uploadFail, "deploy");
            }

            uploadedCount++;
            bytesUploaded += source.Bytes;
        }

        var uploadMs = Stopwatch.GetElapsedTime(uploadStarted).TotalMilliseconds;
        return new PreparedAppUpload(
            project,
            appName,
            module,
            assetEntries,
            blobSources.Count,
            uploadedCount,
            bytesUploaded,
            assetBytes,
            buildMs,
            validateMs,
            assetsMs,
            checkMs,
            uploadMs,
            totalStarted,
            originalModulePath,
            symbolPath,
            stripWorkDir);
    }

    internal static async ValueTask<AppDeployResult> ExecuteAsync(
        AppsClient apps,
        string projectId,
        AppDeployRequest options,
        CancellationToken ct)
    {
        var preparedResult = await PrepareAndUploadAsync(apps, projectId, options, ct).ConfigureAwait(false);
        if (preparedResult is AppDeployFailure fail)
        {
            return fail;
        }

        using var prepared = preparedResult switch
        {
            PreparedAppUpload p => p,
            AppDeployFailure => throw new InvalidOperationException(),
        };

        double symbolsMs = 0;
        try
        {
            symbolsMs = await AppSymbolsHook.UploadAfterBuildAsync(apps, projectId, prepared, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            Console.Error.WriteLine(AppAnsi.Yellow($"warning: symbol upload failed ({ex.Message}); continuing deploy.", error: true));
        }

        var activateStarted = Stopwatch.GetTimestamp();
        var manifestToUpload = StripComponentForUpload(prepared.Project.RawManifest);
        var releaseRequest = new CreateAppReleaseRequest(
            manifestToUpload,
            prepared.Module.Sha256,
            prepared.Assets.Count > 0 ? prepared.Assets : null,
            options.ExpectedVersion,
            options.CreateOnly);
        var releaseOutcome = await apps.CreateReleaseAsync(projectId, prepared.AppName, releaseRequest, ct).ConfigureAwait(false);
        if (releaseOutcome is ApiFailure releaseFail)
        {
            return FromApiFailure(releaseFail, "deploy");
        }

        var deployed = releaseOutcome switch
        {
            HostedReleaseAppInfo info => info,
            ApiFailure => throw new InvalidOperationException(),
        };
        var activateMs = Stopwatch.GetElapsedTime(activateStarted).TotalMilliseconds;

        if (options.Endpoint is not null && !string.IsNullOrEmpty(options.Token))
        {
            try
            {
                var attached = await AppSymbolsHook.AttachPendingAsync(options.Endpoint, options.Token, projectId, prepared.AppName, deployed.Version, ct).ConfigureAwait(false);
                if (!attached)
                {
                    Console.Error.WriteLine(AppAnsi.Yellow("warning: symbols were not attached to this release.", error: true));
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                Console.Error.WriteLine(AppAnsi.Yellow($"warning: attaching symbols failed ({ex.Message}); release is still live.", error: true));
            }
        }

        var totalMs = Stopwatch.GetElapsedTime(prepared.TotalStarted).TotalMilliseconds;

        return new AppDeploySummary(
            deployed,
            prepared.BlobsTotal,
            prepared.BlobsUploaded,
            prepared.BytesUploaded,
            prepared.Module.Bytes,
            prepared.Assets.Count,
            prepared.AssetBytes,
            new AppDeployTimings(prepared.BuildMs, prepared.ValidateMs, prepared.AssetsMs, prepared.CheckMs, prepared.UploadMs, symbolsMs, activateMs, totalMs));
    }

    internal static async Task<int> PreviewCreateAsync(
        AppsClient apps,
        string projectId,
        AppDeployRequest options,
        IReadOnlyDictionary<string, string>? databaseOverrides,
        IReadOnlyDictionary<string, string>? bucketOverrides,
        bool json,
        CancellationToken ct)
    {
        var preparedResult = await PrepareAndUploadAsync(apps, projectId, options, ct).ConfigureAwait(false);
        if (preparedResult is AppDeployFailure fail)
        {
            return AppCliOutput.WriteError(fail.Message, json, fail.Code, fail.RequestId, fail.ExitCode);
        }

        using var prepared = preparedResult switch
        {
            PreparedAppUpload p => p,
            AppDeployFailure => throw new InvalidOperationException(),
        };

        var createStarted = Stopwatch.GetTimestamp();
        var manifestToUpload = StripComponentForUpload(prepared.Project.RawManifest);
        var req = new CreateAppPreviewRequest(
            manifestToUpload,
            prepared.Module.Sha256,
            prepared.Assets.Count > 0 ? prepared.Assets : null,
            databaseOverrides is { Count: > 0 } ? databaseOverrides : null,
            bucketOverrides is { Count: > 0 } ? bucketOverrides : null,
            options.ExpectedVersion);
        var outcome = await apps.CreatePreviewAsync(projectId, prepared.AppName, req, ct).ConfigureAwait(false);
        if (outcome is ApiFailure apiFail)
        {
            return AppCliOutput.WriteApiFailure(apiFail, "preview", json);
        }

        var preview = outcome switch
        {
            HostedPreviewInfo info => info,
            ApiFailure => throw new InvalidOperationException(),
        };
        var createMs = Stopwatch.GetElapsedTime(createStarted).TotalMilliseconds;
        var totalMs = Stopwatch.GetElapsedTime(prepared.TotalStarted).TotalMilliseconds;
        var timings = new AppDeployTimings(prepared.BuildMs, prepared.ValidateMs, prepared.AssetsMs, prepared.CheckMs, prepared.UploadMs, 0, createMs, totalMs);

        if (json)
        {
            return AppCliOutput.WriteJson(new { preview, blobsTotal = prepared.BlobsTotal, blobsUploaded = prepared.BlobsUploaded, bytesUploaded = prepared.BytesUploaded, timingsMs = timings });
        }

        Console.WriteLine($"{AppAnsi.Green("Preview")} {AppAnsi.Bold(preview.Name)}  {AppAnsi.Dim(preview.ShortVersion)}");
        Console.WriteLine($"URL      {AppAnsi.Cyan(preview.Url)}");
        Console.WriteLine($"Expires  {preview.ExpiresAt:u}");
        if (!string.IsNullOrWhiteSpace(preview.BindingWarning))
        {
            Console.Error.WriteLine(AppAnsi.Yellow(preview.BindingWarning, error: true));
        }

        Console.WriteLine($"Blobs    {prepared.BlobsUploaded}/{prepared.BlobsTotal} uploaded ({AppCliOutput.FormatBytes(prepared.BytesUploaded)})");
        Console.WriteLine($"Timing   {AppAnsi.Dim(FormatTimings(timings, prepared.Assets.Count))}");
        return AppExitCodes.Ok;
    }

    internal static int WriteSummary(AppDeploySummary summary, bool json)
    {
        if (json)
        {
            return AppCliOutput.WriteJson(new
            {
                app = summary.App.Name,
                projectId = summary.App.ProjectId,
                url = summary.App.Url,
                version = summary.App.Version,
                blobsTotal = summary.BlobsTotal,
                blobsUploaded = summary.BlobsUploaded,
                bytesUploaded = summary.BytesUploaded,
                moduleBytes = summary.ModuleBytes,
                assetCount = summary.AssetCount,
                assetBytes = summary.AssetBytes,
                timingsMs = summary.Timings,
            });
        }

        var t = summary.Timings;
        Console.WriteLine($"{AppAnsi.Green("Deployed")} {AppAnsi.Bold(summary.App.Name)}  {AppAnsi.Dim(AppCliOutput.ShortVersion(summary.App.Version))}");
        Console.WriteLine($"URL      {AppAnsi.Cyan(summary.App.Url)}");
        Console.WriteLine($"Blobs    {summary.BlobsUploaded}/{summary.BlobsTotal} uploaded ({AppCliOutput.FormatBytes(summary.BytesUploaded)})  module {AppCliOutput.FormatBytes(summary.ModuleBytes)}  assets {summary.AssetCount} ({AppCliOutput.FormatBytes(summary.AssetBytes)})");
        Console.WriteLine($"Timing   {AppAnsi.Dim(FormatTimings(t, summary.AssetCount))}");
        return AppExitCodes.Ok;
    }

    private static string FormatTimings(AppDeployTimings t, int assetCount)
    {
        var parts = new List<string>(7);
        if (t.BuildMs > 0)
        {
            parts.Add($"compile {AppCliOutput.FormatDuration(TimeSpan.FromMilliseconds(t.BuildMs))}");
        }

        parts.Add($"validate {AppCliOutput.FormatDuration(TimeSpan.FromMilliseconds(t.ValidateMs))}");
        if (assetCount > 0 || t.AssetsMs >= 1)
        {
            parts.Add($"assets {AppCliOutput.FormatDuration(TimeSpan.FromMilliseconds(t.AssetsMs))}");
        }

        parts.Add($"check {AppCliOutput.FormatDuration(TimeSpan.FromMilliseconds(t.CheckMs))}");
        parts.Add($"upload {AppCliOutput.FormatDuration(TimeSpan.FromMilliseconds(t.UploadMs))}");
        if (t.SymbolsMs >= 1)
        {
            parts.Add($"symbols {AppCliOutput.FormatDuration(TimeSpan.FromMilliseconds(t.SymbolsMs))}");
        }

        parts.Add($"activate {AppCliOutput.FormatDuration(TimeSpan.FromMilliseconds(t.ActivateMs))}");
        parts.Add($"total {AppCliOutput.FormatDuration(TimeSpan.FromMilliseconds(t.TotalMs))}");
        return string.Join("  ", parts);
    }

    private static JsonElement StripComponentForUpload(JsonElement manifest)
    {
        if (manifest.ValueKind != JsonValueKind.Object)
        {
            return manifest;
        }

        if (!manifest.TryGetProperty("component", out _))
        {
            return manifest;
        }

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            foreach (var prop in manifest.EnumerateObject())
            {
                if (!string.Equals(prop.Name, "component", StringComparison.Ordinal))
                {
                    prop.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
        }

        using var doc = JsonDocument.Parse(ms.ToArray());
        return doc.RootElement.Clone();
    }

    private static AppDeployFailure FromApiFailure(ApiFailure failure, string command)
    {
        var message = !string.IsNullOrWhiteSpace(failure.Message) ? failure.Message : $"Server rejected {command}.";
        if (failure.OutcomeUnknown && failure.Code != "hosting_disabled")
        {
            message = $"The change may have succeeded. Run ts app status before retrying. ({message})";
        }

        return new AppDeployFailure(message, failure.Code, AppCliOutput.ExitCodeFor(failure), failure.RequestId);
    }
}
