using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using TerraScale.Cli.Apps;
using TerraScale.Cli.Auth;
using TerraScale.Cli.Toolchains;
using TerraScale.Hosting;

namespace TerraScale.Cli.Doctor;

internal static class DoctorCommand
{
    private sealed record Check(string Code, bool Ok, string Message, string? Fix = null);
    private const string Usage = "ts doctor [folder] [--json] [--fix]";
    private static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;

    internal static async Task<int> RunAsync(string[] args, CancellationToken ct)
    {
        var json = args.Contains("--json");
        if (args.Any(a => a is "--help" or "-h" or "help"))
        {
            return Program.Print(Usage, json);
        }
        var folders = args.Where(a => a is not ("--fix" or "--json")).ToArray();
        if (folders.Length > 1 || folders.Any(a => a.StartsWith('-')))
        {
            return Program.Error("Run " + Usage, json, "invalid_arguments");
        }
        var root = Path.GetFullPath(folders.FirstOrDefault() ?? ".");
        if (!Directory.Exists(root))
        {
            return Program.Error("Choose an existing app folder.", json, "folder_missing");
        }
        var checks = new List<Check>();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var last = Path.Combine(home, ".terrascale", "last-check");
        var update = Env("TS_NO_UPDATE") == "1" ? "updates disabled" : File.Exists(last)
            ? $"last update check {File.GetLastWriteTimeUtc(last):yyyy-MM-dd HH:mm} UTC" : "no update check recorded";
        checks.Add(new("cli", true, $"ts {CliInfo.Version}, {update}"));
        var bin = Path.Combine(home, ".local", "bin");
        var link = Path.Combine(bin, "ts");
        var canLink = !OperatingSystem.IsWindows() && Path.GetFileName(Environment.ProcessPath) == "ts" &&
            Find("ts", []) is null && (Env("PATH") ?? "").Split(Path.PathSeparator).Contains(bin) &&
            Directory.Exists(bin) && new FileInfo(link).LinkTarget is null;
        var cacheHome = OperatingSystem.IsWindows() ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : OperatingSystem.IsMacOS() ? Path.Combine(home, "Library", "Caches") : Env("XDG_CACHE_HOME") ?? Path.Combine(home, ".cache");
        var cache = Path.GetFullPath(Env("TS_CACHE_DIR") ?? Path.Combine(cacheHome, "terrascale"));
        var fix = args.Contains("--fix");
        var canCreate = !Directory.Exists(cache) && !File.Exists(cache);
        if ((canCreate || canLink) && !fix && Program.Interactive(json))
        {
            var actions = new List<string>();
            if (canCreate)
            {
                actions.Add("create the cache folder");
            }
            if (canLink)
            {
                actions.Add("link ts in ~/.local/bin");
            }
            Console.Error.Write($"Should I {string.Join(" and ", actions)}? [y/N] ");
            fix = (await Console.In.ReadLineAsync(ct))?.Trim().ToLowerInvariant() is "yes" or "y";
        }
        if (canLink && fix)
        {
            try
            {
                File.CreateSymbolicLink(link, Environment.ProcessPath!);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
        checks.Add(Find("ts", []) is null
            ? new("path", false, "ts is missing from PATH.", "Add the ts installation folder to PATH.")
            : new("path", true, "ts is on PATH."));
        checks.Add(Cache(cache, fix && canCreate));
        LoadedAppProject? project = null;
        var detection = await AppDetector.DetectAsync(root, ct);
        try
        {
            var loaded = detection is DetectedApp { Language: "static" } site
                ? AppStatic.Project(site, null) : await AppProjectLoader.LoadAsync(root, false, ct);
            project = loaded switch
            {
                LoadedAppProject value => value,
                HostingError => null,
            };
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidOperationException or UnauthorizedAccessException)
        {
        }
        checks.Add(project is null ? new("manifest", false, "Missing or invalid app configuration.", "Check terrascale.app.json and terrascale.dev.json or supply a static index.html.")
            : new("manifest", true, detection is DetectedApp { Language: "static" } ? "Static site, no manifest needed." : "App configuration is valid."));
        if (detection is DetectedApp app)
        {
            checks.Add(new("language", true, app.Language));
            checks.Add(await CompilerAsync(app, ct));
        }
        else
        {
            checks.Add(new("language", false, "No single app detected.", "Choose a folder containing one app or index.html."));
        }
        await GitAsync(root, checks, ct);
        await ServerAsync(root, project, checks, ct);
        var ok = checks.All(c => c.Ok);
        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { ok, checks }, Program.CompactJson));
        }
        else
        {
            foreach (var check in checks)
            {
                Console.WriteLine($"{(check.Ok ? "ok" : "error")}  {check.Code}  {check.Message} {check.Fix}".TrimEnd());
            }
        }
        return ok ? 0 : 1;
    }

    private static Check Cache(string folder, bool fix)
    {
        try
        {
            if (fix)
            {
                Directory.CreateDirectory(folder);
            }
            if (!Directory.Exists(folder))
            {
                return new("cache", false, "Cache folder is missing.", "Run ts doctor --fix or set TS_CACHE_DIR.");
            }
            using var probe = new FileStream(Path.Combine(folder, Guid.NewGuid().ToString("N")), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            var bytes = new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions
            {
                RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false,
            }).Sum(file => file.Length);
            return new("cache", true, $"Writable, {AppCliOutput.FormatBytes(bytes)}.");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return new("cache", false, "Cannot read or write the cache.", "Set TS_CACHE_DIR to a writable folder.");
        }
    }

    private static string? Find(string command, IReadOnlyList<string> extra)
    {
        var names = OperatingSystem.IsWindows() ? new[] { command + ".exe", command + ".cmd" } : [command];
        return extra.Concat((Env("PATH") ?? "").Split(Path.PathSeparator)).Where(Path.IsPathFullyQualified)
            .SelectMany(dir => names.Select(name => Path.Combine(dir, name))).FirstOrDefault(File.Exists);
    }

    private static async Task<string> ReadAsync(string? file, string directory, string[] arguments, CancellationToken ct)
    {
        if (file is null)
        {
            return "";
        }
        var info = new ProcessStartInfo(file, arguments)
        {
            WorkingDirectory = directory, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        info.Environment.Remove("TS_API_KEY");
        info.Environment["GOTOOLCHAIN"] = "local";
        info.Environment["RUSTUP_AUTO_INSTALL"] = "0";
        info.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        info.Environment["DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"] = "1";
        info.Environment["NO_UPDATE_NOTIFIER"] = "1";
        info.Environment["COREPACK_ENABLE_NETWORK"] = "0";
        info.Environment["NPM_CONFIG_OFFLINE"] = "true";
        info.Environment["DART_SUPPRESS_ANALYTICS"] = "true";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            using var process = Process.Start(info)!;
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
                return process.ExitCode == 0 ? (await output + " " + await errors).Trim() : "";
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                process.Kill(true);
                return "";
            }
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception)
        {
            return "";
        }
    }

    private static async Task<Check> CompilerAsync(DetectedApp app, CancellationToken ct)
    {
        if (app is { Language: "static", BuildCommand.Length: 0 })
        {
            return new("compiler", true, "Finished files need no compiler.");
        }
        var tool = app.Language switch
        {
            "static" => app.BuildCommand.Split(' ')[0],
            "ts" => "bun",
            "csharp" => "dotnet",
            "python" => "python3",
            "c" or "cpp" => "zig",
            "swift" => "swiftc",
            "rust" => "rustc",
            "kotlin" => "kotlinc-js",
            _ => app.Language,
        };
        var env = await ToolchainManager.EnsureAsync(tool == "bun" ? "ts" : app.Language, false, null, ct);
        var paths = env switch
        {
            ToolchainEnvironment ready => ready.PathEntries,
            ToolchainFailure => Array.Empty<string>(),
        };
        var file = Find(tool, paths);
        var version = await ReadAsync(file, Path.GetDirectoryName(file) ?? app.Directory,
            [tool is "go" or "zig" ? "version" : tool == "kotlinc-js" ? "-version" : "--version"], ct);
        var number = Regex.Match(version, @"\d+\.\d+(?:\.\d+)?").Value;
        return number.Length > 0 && (env is ToolchainEnvironment || tool is "npm" or "pnpm" or "yarn")
            ? new("compiler", true, $"{tool} {number}")
            : new("compiler", false, $"{tool} {number} is missing or incompatible.", $"Install {tool} or run ts build.");
    }

    private static async Task GitAsync(string folder, List<Check> checks, CancellationToken ct)
    {
        var git = Find("git", []);
        var root = await ReadAsync(git, folder, ["rev-parse", "--show-toplevel"], ct);
        if (!Directory.Exists(root))
        {
            checks.Add(new("git", true, "No Git repository. GitHub deployment is optional."));
            return;
        }
        var origin = await ReadAsync(git, root, ["remote", "get-url", "origin"], ct);
        var github = origin.Contains("github.com", StringComparison.OrdinalIgnoreCase);
        checks.Add(new("git", true, origin.Length == 0 ? "No origin remote. Add one to enable GitHub deployment." : "Git origin configured."));
        var workflow = Path.Combine(root, ".github", "workflows", "terrascale.yml");
        checks.Add(!github || File.Exists(workflow) ? new("workflow", true, github ? "GitHub workflow found." : "No GitHub origin.")
            : new("workflow", false, "GitHub workflow missing.", "Run ts ci github to enable GitHub deployments."));
    }

    private static async Task ServerAsync(string root, LoadedAppProject? project, List<Check> checks, CancellationToken ct)
    {
        var auth = await CliConnections.InspectAsync(root, ct);
        var remaining = auth.ExpiresAt - TimeProvider.System.GetUtcNow();
        var signedIn = auth.Token is not null && (remaining is null || remaining > TimeSpan.Zero);
        checks.Add(signedIn ? new("sign_in", true, remaining is { } time ? $"Signed in for {time.TotalMinutes:F0} more minutes." : "API key configured.")
            : new("sign_in", false, "No active sign-in.", "Run ts login or set TS_API_URL, TS_PROJECT_ID and TS_API_KEY."));
        checks.Add(auth.Project is null ? new("project", false, "No project linked.", "Run ts login in the app folder.") : new("project", true, "Project configured."));
        if (auth.Server is null)
        {
            checks.Add(new("api", false, "No trusted API endpoint.", "Run ts login --endpoint URL."));
            return;
        }
        using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        try
        {
            var canCheck = signedIn && auth.Project is not null;
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(auth.Server, canCheck ? $"projects/{auth.Project}/databases" : "ready"));
            if (canCheck)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
            }
            var start = TimeProvider.System.GetUtcNow();
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            var midpoint = start + (TimeProvider.System.GetUtcNow() - start) / 2;
            checks.Add(new("api", true, "API reachable."));
            var seconds = (response.Headers.Date - midpoint)?.TotalSeconds;
            checks.Add(seconds is >= -60 and <= 60 ? new("clock", true, $"Clock difference {seconds:F0} s.")
                : new("clock", false, "Server time missing or clock differs by over a minute.", "Check automatic time synchronization."));
            if (!canCheck)
            {
                return;
            }
            if (!response.IsSuccessStatusCode)
            {
                checks.Add(new("access", false, "Cannot access project.", "Check the project and run ts login again."));
                return;
            }
            checks.Add(new("access", true, "Project accessible."));
            if (project is not null)
            {
                using var client = new TerraScaleClient(new TerraScaleClientOptions { BaseUrl = auth.Server, Token = auth.Token, HttpClient = http, MaxAttempts = 1 });
                var failure = await AppDatabaseSetup.CheckAsync(client, auth.Project!, project, project.Manifest.Name, false, true, false, null, ct);
                checks.Add(failure is null ? new("resources", true, "Required databases and secrets are available.")
                    : failure.Code == "missing_resources"
                        ? new("resources", false, failure.Message.Split('\n')[0], "Run ts deploy --create-databases and ts secrets set for missing secrets.")
                        : new("resources", false, "Cannot inspect databases or secrets.", "Check project permissions."));
            }
        }
        catch (Exception e) when (e is HttpRequestException or FormatException || e is OperationCanceledException && !ct.IsCancellationRequested)
        {
            checks.Add(new("api", false, "API request failed.", "Check TS_API_URL and the connection."));
        }
    }
}
