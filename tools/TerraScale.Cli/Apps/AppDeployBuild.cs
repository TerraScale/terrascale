using System.Diagnostics;
using System.Text.Json.Nodes;
using TerraScale.Cli.Toolchains;
using TerraScale.Hosting;

namespace TerraScale.Cli.Apps;

internal sealed record AppDeployBuild(LoadedAppProject Project, AppModuleArtifact Module, string? Command,
    bool Cached, double BuildMs, double ValidateMs, IReadOnlyList<LocalAppAsset>? StaticAssets = null)
{
    internal string SourcePath { get; init; } = Module.FullPath;
}

internal readonly union AppDeployBuildResult(AppDeployBuild, AppDeployFailure);

internal static partial class AppDeployCommand
{
    private sealed class DownloadProgress : IProgress<ToolchainProgress>
    {
        private long last;
        public void Report(ToolchainProgress value)
        {
            if (value.BytesDone > 0 && value.BytesDone != value.BytesTotal && Stopwatch.GetElapsedTime(last).TotalMilliseconds < 150)
            {
                return;
            }
            last = Stopwatch.GetTimestamp();
            var total = value.BytesTotal is long bytes ? $" / {AppCliOutput.FormatBytes(bytes)}" : "";
            Console.Error.Write($"\rdownload  {value.Name}  {AppCliOutput.FormatBytes(value.BytesDone)}{total}");
        }

        internal void Finish()
        {
            if (last != 0)
            {
                Console.Error.WriteLine();
            }
        }
    }

    internal static async Task<int> BuildAsync(AppDeployRequest options, bool json, CancellationToken ct)
    {
        var result = await CompileAsync(options, null, ct);
        return result switch
        {
            AppDeployFailure error => Program.Error(error.Message, json, error.Code, error.RequestId, error.ExitCode),
            AppDeployBuild build => WriteBuild(build, json),
        };
    }

    private static int WriteBuild(AppDeployBuild build, bool json)
    {
        var module = build.Module;
        if (json)
        {
            return AppCliOutput.WriteJson(new { path = module.FullPath, module.Bytes, module.Sha256, build.BuildMs, buildCached = build.Cached });
        }
        Console.WriteLine($"{module.FullPath}  {AppCliOutput.FormatBytes(module.Bytes)}  {AppCliOutput.FormatDuration(TimeSpan.FromMilliseconds(build.BuildMs))}");
        return AppExitCodes.Ok;
    }

    private static async ValueTask<AppDeployBuildResult> CompileAsync(AppDeployRequest options, string? captureDirectory, CancellationToken ct)
    {
        await using var gate = await AppBuildCache.LockAsync(options.Directory, options.ShowProgress, ct);
        var result = await CompileLockedAsync(options, ct);
        return result switch
        {
            AppDeployFailure failure => failure,
            AppDeployBuild build when captureDirectory is null => build,
            AppDeployBuild build => Capture(build, captureDirectory),
        };
    }

    private static AppDeployBuild Capture(AppDeployBuild build, string directory)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "app.wasm");
        File.Copy(build.Module.FullPath, path, overwrite: true);
        return build with { Module = build.Module with { FullPath = path }, SourcePath = build.SourcePath };
    }

    private static async ValueTask<AppDeployBuildResult> CompileLockedAsync(AppDeployRequest options, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        if (options.WasmOverride is null && AppStatic.Detect(options.Directory) is { } site)
        {
            return await AppStatic.BuildAsync(site, options, ct);
        }
        var loaded = await AppProjectLoader.LoadAsync(options.Directory, false, ct);
        if (loaded is HostingError invalid)
        {
            return new AppDeployFailure(invalid.Message, invalid.Code, AppExitCodes.Usage);
        }
        var project = loaded switch
        {
            LoadedAppProject value => value,
            HostingError => throw new InvalidOperationException(),
        };
        var command = options.Development ? project.DevConfig.DevBuild : project.DevConfig.Build;
        var directory = project.Directory;
        var component = project.ComponentRelativePath;
        var cached = false;
        if (!options.NoBuild && (command is not null || options.WasmOverride is null))
        {
            ToolchainEnvironment? tools = null;
            var detection = await AppDetector.DetectAsync(directory, ct);
            var explicitCommand = command is not null;
            var toolLanguage = options.Language ?? (detection switch
            {
                DetectedApp detected => detected.Language,
                AmbiguousApp => null,
                UnknownApp => null,
            });
            string? warning = null;
            if (command is null)
            {
                if (detection is UnknownApp unknown)
                {
                    return new AppDeployFailure(unknown.Message, "unknown_app", AppExitCodes.Usage);
                }
                IReadOnlyList<DetectedApp> candidates = detection switch
                {
                    DetectedApp single => [single],
                    AmbiguousApp ambiguous => ambiguous.Candidates,
                    UnknownApp => [],
                };
                var language = options.Language ?? project.DevConfig.Language;
                var folder = options.Language is null ? project.DevConfig.BuildDirectory : null;
                var matches = candidates.Where(app => (language is null || app.Language == language)
                    && (folder is null || Path.GetRelativePath(directory, app.Directory) == folder)).ToArray();
                DetectedApp selected;
                if (matches.Length == 1)
                {
                    selected = matches[0];
                }
                else
                {
                    var choices = string.Join(" or ", candidates.Select(app => $"--language {app.Language}").Distinct());
                    var ambiguity = new AppDeployFailure($"Choose an app folder and pass {choices}.", "ambiguous_app", AppExitCodes.Usage);
                    if (matches.Length == 0 || !Program.Interactive(!options.ShowProgress))
                    {
                        return ambiguity;
                    }
                    for (var i = 0; i < matches.Length; i++)
                    {
                        Console.Error.WriteLine($"{i + 1}. {matches[i].Language}  {matches[i].Directory}");
                    }
                    Console.Error.Write("Build which app? ");
                    if (!int.TryParse(await Console.In.ReadLineAsync(ct), out var choice) || choice < 1 || choice > matches.Length)
                    {
                        return ambiguity;
                    }
                    selected = matches[choice - 1];
                    var path = Path.Combine(directory, AppDevConfig.FileName);
                    var config = File.Exists(path) ? JsonNode.Parse(await File.ReadAllTextAsync(path, ct))!.AsObject() : new JsonObject();
                    config["language"] = selected.Language;
                    config["buildDirectory"] = Path.GetRelativePath(directory, selected.Directory);
                    var temp = path + "." + Guid.NewGuid().ToString("N");
                    try
                    {
                        await File.WriteAllTextAsync(temp, config.ToJsonString(System.Text.Json.JsonSerializerOptions.Web), ct);
                        File.Move(temp, path, true);
                    }
                    finally
                    {
                        File.Delete(temp);
                    }
                }
                directory = selected.Directory;
                command = selected.BuildCommand;
                try
                {
                    component = Path.GetRelativePath(project.Directory, AppProjectLoader.ResolveSafePath(directory, selected.ComponentPath));
                }
                catch (ArgumentException ex)
                {
                    return new AppDeployFailure(ex.Message, "invalid_app", AppExitCodes.Usage);
                }
                toolLanguage = selected.Language;
            }
            if (toolLanguage is not null)
            {
                if (options.ShowProgress)
                {
                    Console.Error.WriteLine($"toolchain  {toolLanguage}");
                }
                var progress = Program.Interactive(!options.ShowProgress) ? new DownloadProgress() : null;
                var ensured = await ToolchainManager.EnsureAsync(toolLanguage, true, progress, ct);
                progress?.Finish();
                switch (ensured)
                {
                    case ToolchainFailure failure when explicitCommand && !AppBuildCache.IsTemplateCommand(command):
                        warning = failure.Message;
                        if (options.ShowProgress || options.Development)
                        {
                            Console.Error.WriteLine($"warning: {warning}");
                        }
                        break;
                    case ToolchainFailure failure:
                        return new AppDeployFailure(failure.Message, failure.Code, AppExitCodes.Error);
                    case ToolchainEnvironment environment:
                        tools = environment;
                        break;
                }
            }

            var env = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .ToDictionary(e => (string)e.Key, e => (string)e.Value!, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            env.Remove("TS_API_KEY");
            env.Remove("_");
            if (tools is not null)
            {
                foreach (var variable in tools.Variables)
                {
                    env[variable.Key] = variable.Value;
                }
                env["PATH"] = string.Join(Path.PathSeparator, tools.PathEntries.Append(env.GetValueOrDefault("PATH") ?? ""));
            }
            AppBuildCache.Prepare(command, env);
            var cache = options.NoCache || options.Development || options.WasmOverride is not null ? null
                : await AppBuildCache.OpenAsync(directory, component, command, env, tools?.PathEntries ?? [], ct);
            cached = cache is not null && await cache.RestoreAsync(ct);
            if (options.ShowProgress)
            {
                Console.Error.WriteLine(cached ? "build cached" : "compile");
            }
            if (!cached)
            {
                var result = options.Compiler is { } compiler && command == AppKotlinCompiler.Command && tools is not { PathEntries.Count: > 0 }
                    ? await compiler.BuildAsync(ct)
                    : await AppBuildRunner.RunAsync(directory, command, options.StreamBuildOutput, ct, env);
                if (result.ExitCode != 0)
                {
                    var reason = warning is null ? "" : warning + "\n";
                    return new AppDeployFailure($"{reason}Build failed (exit {result.ExitCode}).\n{result.Output}".TrimEnd(),
                        "build_failed", AppExitCodes.Error, BuildFailed: true);
                }
                if (cache is not null)
                {
                    await cache.SaveAsync(ct);
                }
            }
        }
        var buildMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var validate = Stopwatch.GetTimestamp();
        var reloaded = await AppProjectLoader.LoadAsync(project.Directory, false, ct);
        if (reloaded is HostingError error)
        {
            return new AppDeployFailure(error.Message, error.Code, AppExitCodes.Usage);
        }
        if (reloaded is LoadedAppProject updated)
        {
            project = updated;
        }
        component = directory == project.Directory ? project.ComponentRelativePath ?? component : component;
        if (component is null && options.WasmOverride is null)
        {
            return new AppDeployFailure("Set component in terrascale.app.json or pass --wasm FILE.", "invalid_app", AppExitCodes.Usage);
        }
        try
        {
            var path = options.WasmOverride is null ? AppProjectLoader.ResolveSafePath(project.Directory, component!)
                : Path.GetFullPath(options.WasmOverride);
            return await AppBuildRunner.ValidateModuleAsync(path, ct) switch
            {
                HostingError err => new AppDeployFailure(err.Message, err.Code, AppExitCodes.Usage),
                AppModuleArtifact module => new AppDeployBuild(project, module, command, cached, buildMs, Stopwatch.GetElapsedTime(validate).TotalMilliseconds),
            };
        }
        catch (ArgumentException ex)
        {
            return new AppDeployFailure(ex.Message, "invalid_app", AppExitCodes.Usage);
        }
    }
}
