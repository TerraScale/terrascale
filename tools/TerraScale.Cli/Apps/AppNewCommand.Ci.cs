using System.Diagnostics;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using TerraScale.Cli.Auth;
using TerraScale.Cli.Toolchains;

namespace TerraScale.Cli.Apps;

internal static partial class AppNewCommand
{
    private sealed record TrustList(TrustEntry[] Items);
    private sealed record TrustEntry(string Repository, string App, string ProductionBranch, bool AllowPreviews, string? Environment, DateTimeOffset CreatedAt, DateTimeOffset? LastUsedAt);

    private const string WorkflowName = "name: TerraScale (ts ci github)";

    internal static int WriteCiHelp(bool json = false) =>
        Program.Print("ts ci github [folder] [--json]  Connect this GitHub repository and write .github/workflows/terrascale.yml.", json);

    internal static async Task<int> RunCiAsync(string[] args, CancellationToken ct)
    {
        var json = args.Contains("--json", StringComparer.Ordinal);
        args = args.Where(arg => arg != "--json").ToArray();
        if (args.Length == 0 || args.Any(arg => arg is "--help" or "help" or "-h"))
        {
            return WriteCiHelp(json);
        }
        if (args[0] != "github" || args.Length > 2 || args.ElementAtOrDefault(1)?.StartsWith('-') == true)
        {
            return AppCliOutput.WriteError("Run ts ci github [folder] [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }
        try
        {
            return await ConfigureGitHubAsync(Path.GetFullPath(args.ElementAtOrDefault(1) ?? "."), json, ct);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception
            or HttpRequestException or JsonException || error is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return AppCliOutput.WriteError("Check Git, folder permissions and network access, then run ts ci github again.", json, "github_setup_failed");
        }
    }

    private static async Task<int> ConfigureGitHubAsync(string folder, bool json, CancellationToken ct)
    {
        async Task<string> Git(params string[] arguments)
        {
            var start = new ProcessStartInfo("git") { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true };
            start.Environment["GIT_TERMINAL_PROMPT"] = "0";
            start.Environment["GIT_SSH_COMMAND"] = "ssh -o BatchMode=yes";
            foreach (var argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }
            using var process = Process.Start(start)!;
            using var cancel = ct.Register(() => { if (!process.HasExited) { process.Kill(true); } });
            var errors = process.StandardError.ReadToEndAsync(ct);
            var output = await process.StandardOutput.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            await errors;
            return process.ExitCode == 0 ? output.TrimEnd('\r', '\n') : "";
        }

        var root = await Git("rev-parse", "--show-toplevel");
        var origin = await Git("remote", "get-url", "origin");
        var remote = Regex.Match(origin, @"\A(?:https://github\.com/|git@github\.com:|ssh://git@github\.com/)([\w.-]+/[\w.-]+?)(?:\.git)?/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (root.Length == 0 || !remote.Success)
        {
            return AppCliOutput.WriteError("Run this in an app with a GitHub origin remote.", json, "github_remote_required");
        }
        var repository = remote.Groups[1].Value;
        var relative = Path.GetRelativePath(root, folder).Replace(Path.DirectorySeparatorChar, '/');
        var path = Path.Combine(root, ".github", "workflows", "terrascale.yml");
        var exists = File.Exists(path);
        if (new FileInfo(path).LinkTarget != null || exists && !File.ReadLines(path).Take(1).Contains(WorkflowName))
        {
            return AppCliOutput.WriteError("Kept your .github/workflows/terrascale.yml. Move it before running ts ci github.", json, "workflow_exists");
        }
        var branch = await Git("symbolic-ref", "--quiet", "--short", "refs/remotes/origin/HEAD");
        branch = branch.StartsWith("origin/", StringComparison.Ordinal) ? branch[7..]
            : Regex.Match(await Git("ls-remote", "--symref", "origin", "HEAD"), @"^ref: refs/heads/([^\t]+)\tHEAD").Groups[1].Value;
        if (branch.Length == 0 || branch.Contains("${{", StringComparison.Ordinal) || relative.Contains("${{", StringComparison.Ordinal)
            || Program.HasControlChars(relative) || relative.StartsWith("../", StringComparison.Ordinal))
        {
            return AppCliOutput.WriteError("Check the app path and run git remote set-head origin --auto.", json, "invalid_repository");
        }
        var app = await AppProjectLoader.TryReadManifestNameAsync(folder, ct) ?? new DirectoryInfo(folder).Name.ToLowerInvariant();
        if (!TerraScale.Hosting.AppOrigins.IsValidName(app))
        {
            return AppCliOutput.WriteError($"Set a valid app name in {AppProjectLoader.ManifestFileName}.", json, "invalid_app");
        }
        var language = (await AppDetector.DetectAsync(folder, ct)) switch
        {
            DetectedApp detected => detected.Language,
            AmbiguousApp => null,
            UnknownApp => null,
        };
        if (language is null)
        {
            return AppCliOutput.WriteError("Run ts ci github in a folder with one detectable app.", json, "unknown_language");
        }
        var version = typeof(AppNewCommand).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var revision = Regex.Match(version ?? "", @"\+([0-9a-f]{40})(?:$|\.)").Groups[1].Value;
        if (revision.Length == 0)
        {
            return AppCliOutput.WriteError("Install a released ts CLI to pin the GitHub action.", json, "missing_revision");
        }
        var resolved = await CliConnections.ResolveAsync(folder, Program.Interactive(json), ct);
        return resolved switch
        {
            CliAuthFailure failure => AppCliOutput.WriteError(failure.Message, json, failure.Code),
            CliConnection connection => await RegisterAsync(connection),
        };

        async Task<int> RegisterAsync(CliConnection connection)
        {
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", connection.Token);
            var url = new Uri(connection.Endpoint, $"/projects/{Uri.EscapeDataString(connection.ProjectId)}/github/trusts");
            using var body = JsonContent.Create(new { repository, app, productionBranch = branch, allowPreviews = true }, options: Program.CompactJson);
            using var response = await client.PostAsync(url, body, ct);
            var registered = response.IsSuccessStatusCode;
            if (response.StatusCode == System.Net.HttpStatusCode.Conflict)
            {
                using var list = await client.GetAsync(url, ct);
                registered = list.IsSuccessStatusCode
                    && await list.Content.ReadFromJsonAsync<TrustList>(Program.CompactJson, ct) is { Items: { } items }
                    && items.Any(item => string.Equals(repository, item.Repository, StringComparison.OrdinalIgnoreCase)
                        && item.App == app && item.ProductionBranch == branch && item.AllowPreviews && item.Environment is null
                        && (item.LastUsedAt.HasValue || item.CreatedAt.AddDays(7) > TimeProvider.System.GetUtcNow()));
            }
            if (!registered)
            {
                return AppCliOutput.WriteError($"Could not connect GitHub (HTTP {(int)response.StatusCode}). Check project permissions and existing trusts.", json, "github_trust_failed");
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var yaml = BuildGitHubWorkflow(branch, revision, relative, app, language, typeof(AppNewCommand).Assembly.GetName().Version!.ToString(3));
            await using var stream = new FileStream(path, exists ? FileMode.Truncate : FileMode.CreateNew, FileAccess.Write);
            await using var writer = new StreamWriter(stream);
            await writer.WriteLineAsync(yaml.AsMemory(), ct);
            const string next = "Commit and push .github/workflows/terrascale.yml.";
            if (json)
            {
                return AppCliOutput.WriteJson(new { repository, productionBranch = branch, app, path, next });
            }
            Console.WriteLine($"Connected {repository} to {app}. {next}");
            return AppExitCodes.Ok;
        }
    }

    private static string BuildGitHubWorkflow(string branch, string revision, string folder, string app, string language, string cliVersion) => $$$"""
        {{{WorkflowName}}}
        on:
          push:
            branches: [{{{JsonSerializer.Serialize(branch, Program.CompactJson)}}}]
          pull_request:
            types: [opened, synchronize, reopened, closed]
        permissions:
          contents: read
          id-token: write
          pull-requests: write
        concurrency:
          group: terrascale-${{ github.event.pull_request.number || 'production' }}
          cancel-in-progress: ${{ github.event_name == 'pull_request' }}
          queue: ${{ github.event_name == 'push' && 'max' || 'single' }}
        jobs:
          deploy:
            runs-on: ubuntu-latest
            steps:
              - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1
                with:
                  persist-credentials: false
              - uses: TerraScale/terrascale/deploy-action@{{{revision}}}
                with:
                  app: '{{{app}}}'
                  language: '{{{language}}}'
                  version: '{{{cliVersion}}}'
                  directory: {{{JsonSerializer.Serialize(folder, Program.CompactJson)}}}
        """;
}
