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
    AppDeployTimings Timings, bool BuildCached = false);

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
    AppKotlinCompiler? Compiler = null,
    bool NoCache = false,
    bool NoCheck = false,
    string? Language = null,
    TerraScaleClient? Client = null,
    bool CreateDatabases = false,
    long Started = 0,
    bool GitHub = false);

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
    string? WorkDir = null,
    bool BuildCached = false) : IDisposable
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

internal static partial class AppDeployCommand
{
    internal static readonly TerraScaleRequestOptions ReleaseOptions = new() { Timeout = TimeSpan.FromMinutes(3) };

    internal static async ValueTask<PreparedAppUploadResult> PrepareAndUploadAsync(
        AppsClient apps,
        string projectId,
        AppDeployRequest options,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? databaseOverrides = null,
        IReadOnlyDictionary<string, string>? bucketOverrides = null)
    {
        var workDirectory = Path.Combine(Path.GetTempPath(), "terrascale-symbols", Guid.NewGuid().ToString("N"));
        var ready = false;
        try
        {
            var result = await PrepareAndUploadAsync(apps, projectId, options, workDirectory, databaseOverrides, bucketOverrides, ct);
            ready = result is PreparedAppUpload;
            return result;
        }
        finally
        {
            if (!ready && Directory.Exists(workDirectory))
            {
                Directory.Delete(workDirectory, recursive: true);
            }
        }
    }

    private static async ValueTask<PreparedAppUploadResult> PrepareAndUploadAsync(
        AppsClient apps,
        string projectId,
        AppDeployRequest options,
        string stripWorkDir,
        IReadOnlyDictionary<string, string>? databaseOverrides,
        IReadOnlyDictionary<string, string>? bucketOverrides,
        CancellationToken ct)
    {
        var totalStarted = options.Started == 0 ? Stopwatch.GetTimestamp() : options.Started;
        var result = await CompileAsync(options, Path.Combine(stripWorkDir, "build"), ct);
        if (result is AppDeployFailure failure)
        {
            return failure;
        }
        var build = result switch
        {
            AppDeployBuild value => value,
            AppDeployFailure => throw new InvalidOperationException(),
        };
        var project = build.Project;
        var buildCommand = build.Command;
        var buildMs = build.BuildMs;
        var module = build.Module;
        var appName = options.AppNameOverride ?? project.Manifest.Name;
        if (!HostingOrigins.IsValidName(appName))
        {
            return new AppDeployFailure(
                "App name must be 1 to 32 lowercase ASCII letters, digits or hyphens.",
                "invalid_app",
                AppExitCodes.Usage);
        }

        if (options.GitHub && await AppDatabaseSetup.CheckGitHubAsync(apps, projectId, appName,
            ManifestForUpload(project.RawManifest, appName), project.DevConfig, ct) is { } missingGitHub)
        {
            return missingGitHub;
        }
        if (options.Client is { } client && await AppDatabaseSetup.CheckAsync(client, projectId, project, appName,
            options.CreateDatabases, !options.ShowProgress, options.Development, databaseOverrides, ct, bucketOverrides) is { } missingResources)
        {
            return missingResources;
        }
        var validateStarted = Stopwatch.GetTimestamp();
        var originalModulePath = module.FullPath;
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

        var validateMs = build.ValidateMs + Stopwatch.GetElapsedTime(validateStarted).TotalMilliseconds;

        var assetsStarted = Stopwatch.GetTimestamp();
        WalkAssetsResult assetsResult = build.StaticAssets is { } files ? files : await AppAssetWalker.WalkAsync(project.Directory, project.Manifest.Assets, ct, options.ShowProgress).ConfigureAwait(false);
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
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        AppDeployFailure? uploadError = null;
        var interactive = Program.Interactive(!options.ShowProgress);
        if (options.ShowProgress)
        {
            Console.Error.WriteLine($"upload   {missing.Count}/{digests.Length} files");
        }
        try
        {
            await Parallel.ForEachAsync(missing, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = stop.Token },
                async (digest, token) =>
                {
                    var source = blobSources[digest];
                    for (var attempt = 0; ; attempt++)
                    {
                        await using var stream = new FileStream(source.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
                        var outcome = await apps.UploadBlobAsync(projectId, appName, digest, stream, source.Bytes, source.Compress, null, token);
                        if (outcome is not ApiFailure error)
                        {
                            Interlocked.Add(ref bytesUploaded, source.Bytes);
                            var count = Interlocked.Increment(ref uploadedCount);
                            if (interactive)
                            {
                                Console.Error.Write($"\rupload   {count}/{missing.Count}");
                            }
                            break;
                        }
                        if (!error.IsRetryable || attempt >= 2 || error.RetryAfterSeconds > 10)
                        {
                            if (Interlocked.CompareExchange(ref uploadError, FromApiFailure(error, "deploy"), null) is null)
                            {
                                await stop.CancelAsync();
                            }
                            break;
                        }
                        await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(250 << attempt, (error.RetryAfterSeconds ?? 0) * 1000)), TimeProvider.System, token);
                    }
                });
        }
        catch (OperationCanceledException) when (uploadError is not null && !ct.IsCancellationRequested)
        {
            return uploadError;
        }
        finally
        {
            if (interactive && missing.Count > 0)
            {
                Console.Error.WriteLine();
            }
        }
        if (uploadError is not null)
        {
            return uploadError;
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
            build.SourcePath,
            symbolPath,
            stripWorkDir, build.Cached);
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
            if (options.ShowProgress)
            {
                Console.Error.WriteLine(AppAnsi.Yellow($"warning: symbol upload failed ({ex.Message}); continuing deploy.", error: true));
            }
        }

        var check = !options.NoCheck && !options.Development;
        string? previous = null;
        if (check && !options.CreateOnly)
        {
            var status = await apps.GetAsync(projectId, prepared.AppName, ct);
            if (status is ApiFailure error && error is not NotFound)
            {
                return FromApiFailure(error, "status");
            }
            if (status is HostedReleaseAppInfo current)
            {
                previous = current.Version;
            }
        }
        var deploy = await DeployInfoAsync(prepared, ct);
        var activateStarted = Stopwatch.GetTimestamp();
        var manifestToUpload = ManifestForUpload(prepared.Project.RawManifest, prepared.AppName);
        var releaseRequest = new CreateAppReleaseRequest(
            manifestToUpload,
            prepared.Module.Sha256,
            prepared.Assets.Count > 0 ? prepared.Assets : null,
            options.ExpectedVersion ?? previous,
            options.CreateOnly || (check && previous is null && options.ExpectedVersion is null),
            deploy);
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

        if (check && await CheckReleaseAsync(apps, deployed, options.ExpectedVersion ?? previous, ct) is { } problem)
        {
            var timing = new AppDeployTimings(prepared.BuildMs, prepared.ValidateMs, prepared.AssetsMs, prepared.CheckMs,
                prepared.UploadMs, symbolsMs, activateMs, Stopwatch.GetElapsedTime(prepared.TotalStarted).TotalMilliseconds);
            return problem with { Message = $"{problem.Message}\nURL      {deployed.Url}\nTiming   {FormatTimings(timing, prepared.Assets.Count)}" };
        }

        if (options.Endpoint is not null && !string.IsNullOrEmpty(options.Token))
        {
            try
            {
                var attached = await AppSymbolsHook.AttachPendingAsync(options.Endpoint, options.Token, projectId, prepared.AppName, deployed.Version, ct).ConfigureAwait(false);
                if (!attached && options.ShowProgress)
                {
                    Console.Error.WriteLine(AppAnsi.Yellow("warning: symbols were not attached to this release.", error: true));
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                if (options.ShowProgress)
                {
                    Console.Error.WriteLine(AppAnsi.Yellow($"warning: attaching symbols failed ({ex.Message}); release is still live.", error: true));
                }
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
            new AppDeployTimings(prepared.BuildMs, prepared.ValidateMs, prepared.AssetsMs, prepared.CheckMs, prepared.UploadMs, symbolsMs, activateMs, totalMs), prepared.BuildCached);
    }

    internal static async Task<int> PreviewCreateAsync(
        AppsClient apps,
        string projectId,
        AppDeployRequest options,
        IReadOnlyDictionary<string, string>? databaseOverrides,
        IReadOnlyDictionary<string, string>? bucketOverrides,
        string? key,
        string? data,
        bool refresh,
        bool json,
        CancellationToken ct)
    {
        var preparedResult = await PrepareAndUploadAsync(apps, projectId, options, ct, databaseOverrides ?? new Dictionary<string, string>(), bucketOverrides).ConfigureAwait(false);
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
        var manifestToUpload = ManifestForUpload(prepared.Project.RawManifest, prepared.AppName);
        var choice = await PreparePreviewAsync(apps, projectId, prepared, manifestToUpload, key, data, refresh,
            databaseOverrides is { Count: > 0 }, json, ct);
        if (choice is AppDeployFailure failure)
        {
            return AppCliOutput.WriteError(failure.Message, json, failure.Code, failure.RequestId, failure.ExitCode);
        }
        var selected = choice switch
        {
            PreviewChoice value => value,
            AppDeployFailure => throw new InvalidOperationException(),
        };
        var deploy = await DeployInfoAsync(prepared, ct);
        var req = new CreateAppPreviewRequest(
            manifestToUpload,
            prepared.Module.Sha256,
            prepared.Assets.Count > 0 ? prepared.Assets : null,
            databaseOverrides is { Count: > 0 } ? databaseOverrides : null,
            bucketOverrides is { Count: > 0 } ? bucketOverrides : null,
            options.ExpectedVersion, deploy, selected.Key, selected.Data, prepared.Project.DevConfig.Secrets);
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
        Console.Error.WriteLine("App user sign-in is unavailable in previews.");
        if (preview.Data == "copy" && preview.Secrets is "production" or "fallback")
        {
            Console.Error.WriteLine("This preview has real customer data and production secrets. It can email or charge real customers.");
        }
        var createMs = Stopwatch.GetElapsedTime(createStarted).TotalMilliseconds;
        var totalMs = Stopwatch.GetElapsedTime(prepared.TotalStarted).TotalMilliseconds;
        var timings = new AppDeployTimings(prepared.BuildMs, prepared.ValidateMs, prepared.AssetsMs, prepared.CheckMs, prepared.UploadMs, 0, createMs, totalMs);

        if (json)
        {
            return AppCliOutput.WriteJson(new { preview, buildCached = prepared.BuildCached, blobsTotal = prepared.BlobsTotal, blobsUploaded = prepared.BlobsUploaded, bytesUploaded = prepared.BytesUploaded, timingsMs = timings });
        }

        Console.WriteLine($"{AppAnsi.Green("Preview")} {AppAnsi.Bold(preview.Name)}  {AppAnsi.Dim(preview.ShortVersion)}");
        Console.WriteLine($"Data     {preview.Data}  {preview.CopyState}");
        Console.WriteLine($"Key      {preview.Key ?? "—"}");
        Console.WriteLine($"Expires  {preview.ExpiresAt:u}");
        if (!string.IsNullOrWhiteSpace(preview.BindingWarning))
        {
            Console.Error.WriteLine(AppAnsi.Yellow(preview.BindingWarning, error: true));
        }

        Console.WriteLine($"Blobs    {prepared.BlobsUploaded}/{prepared.BlobsTotal} uploaded ({AppCliOutput.FormatBytes(prepared.BytesUploaded)})");
        Console.WriteLine($"URL      {AppAnsi.Cyan(preview.Url)}");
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
                buildCached = summary.BuildCached,
                timingsMs = summary.Timings,
            });
        }

        var t = summary.Timings;
        Console.WriteLine($"{AppAnsi.Green("Deployed")} {AppAnsi.Bold(summary.App.Name)}  {AppAnsi.Dim(AppCliOutput.ShortVersion(summary.App.Version))}");
        Console.WriteLine($"Blobs    {summary.BlobsUploaded}/{summary.BlobsTotal} uploaded ({AppCliOutput.FormatBytes(summary.BytesUploaded)})  module {AppCliOutput.FormatBytes(summary.ModuleBytes)}  assets {summary.AssetCount} ({AppCliOutput.FormatBytes(summary.AssetBytes)})");
        Console.WriteLine($"URL      {AppAnsi.Cyan(summary.App.Url)}");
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

    private static JsonElement ManifestForUpload(JsonElement manifest, string appName)
    {
        if (manifest.ValueKind != JsonValueKind.Object)
        {
            return manifest;
        }

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            foreach (var prop in manifest.EnumerateObject())
            {
                if (prop.NameEquals("name"))
                {
                    writer.WriteString("name", appName);
                }
                else if (!prop.NameEquals("component"))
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
            message = $"The change may have succeeded. Run ts status before retrying. ({message})";
        }

        return new AppDeployFailure(message, failure.Code, AppCliOutput.ExitCodeFor(failure), failure.RequestId);
    }
}
