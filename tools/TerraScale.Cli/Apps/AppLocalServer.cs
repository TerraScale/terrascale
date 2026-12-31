using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using TerraScale.Hosting;

namespace TerraScale.Cli.Apps;

internal sealed record LocalServerSession(
    Uri Endpoint,
    string ProjectId,
    string ApiKey,
    string DataDirectory,
    bool StartedByUs,
    bool Reused,
    Process? Process) : IAsyncDisposable
{
    public async ValueTask DisposeAsync()
    {
        if (!StartedByUs || Process is null)
        {
            return;
        }

        try
        {
            if (!Process.HasExited)
            {
                Process.Kill(entireProcessTree: true);
                using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await Process.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException or System.ComponentModel.Win32Exception)
        {
        }
        finally
        {
            Process.Dispose();
        }
    }
}

internal sealed record LocalServerState(string Url, int Port, string ProjectId, string ApiKey, int Pid);

internal readonly union LocalServerStartResult(LocalServerSession, HostingError);

internal static class AppLocalServer
{
    private const string LocalProjectId = "00000000000000000000000101";
    private const string StateFileName = "dev-server.json";
    private static readonly HttpClient HealthClient = new() { Timeout = TimeSpan.FromSeconds(2) };

    internal static async ValueTask<LocalServerStartResult> EnsureRunningAsync(
        string projectDirectory,
        int preferredPort,
        CancellationToken ct)
    {
        if (await Auth.CliConnections.DevelopmentAsync(projectDirectory, ct) is { } connection
            && await IsReadyAsync(connection.Endpoint, ct).ConfigureAwait(false))
        {
            var dataDir = Path.Combine(projectDirectory, ".terrascale-data");
            return new LocalServerSession(connection.Endpoint, connection.ProjectId, connection.Token, dataDir, StartedByUs: false, Reused: true, Process: null);
        }

        var localData = Path.Combine(projectDirectory, ".terrascale-data");
        Directory.CreateDirectory(localData);
        var statePath = Path.Combine(localData, StateFileName);

        var existing = await TryReadStateAsync(statePath, ct).ConfigureAwait(false);
        if (existing is not null
            && Uri.TryCreate(existing.Url, UriKind.Absolute, out var existingUri)
            && await IsReadyAsync(existingUri, ct).ConfigureAwait(false))
        {
            return new LocalServerSession(existingUri, existing.ProjectId, existing.ApiKey, localData, StartedByUs: false, Reused: true, Process: null);
        }

        var launch = FindServerLaunch(projectDirectory);
        if (launch is null)
        {
            return HostingError.Invalid(
                "Could not locate the local TerraScale server. Set TS_SERVER_BIN, install TerraScale.Server on PATH, " +
                "run inside the terrascale repo checkout (scripts/local-server.sh), or set TS_API_URL, TS_PROJECT_ID and TS_API_KEY.");
        }

        var port = preferredPort;
        var apiKey = existing?.ApiKey ?? $"ts_key_{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24))}";
        var url = new Uri($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}");

        var startInfo = new ProcessStartInfo(launch.Value.FileName);
        foreach (var arg in launch.Value.Arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        startInfo.ArgumentList.Add("--port");
        startInfo.ArgumentList.Add(port.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("--data");
        startInfo.ArgumentList.Add(localData);
        startInfo.ArgumentList.Add("--key");
        startInfo.ArgumentList.Add(apiKey);
        startInfo.WorkingDirectory = projectDirectory;
        startInfo.UseShellExecute = false;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;

        var process = new Process { StartInfo = startInfo };
        var stderrLines = new Queue<string>(32);
        var stderrLock = new Lock();
        process.OutputDataReceived += (_, _) => { };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null)
            {
                return;
            }

            lock (stderrLock)
            {
                if (stderrLines.Count >= 32)
                {
                    stderrLines.Dequeue();
                }

                stderrLines.Enqueue(e.Data);
            }
        };

        try
        {
            if (!process.Start())
            {
                process.Dispose();
                return new HostingError(503, "server_unavailable", "Failed to start the local TerraScale server.");
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        {
            process.Dispose();
            return new HostingError(503, "server_unavailable", $"Failed to start local server '{launch.Value.FileName}': {ex.Message}");
        }

        var deadline = TimeProvider.System.GetUtcNow().AddMinutes(3);
        while (TimeProvider.System.GetUtcNow() < deadline)
        {
            if (process.HasExited)
            {
                string detail;
                lock (stderrLock)
                {
                    detail = string.Join('\n', stderrLines);
                }

                process.Dispose();
                return new HostingError(503, "server_unavailable",
                    string.IsNullOrWhiteSpace(detail)
                        ? $"Local server exited early with code {process.ExitCode}."
                        : $"Local server exited early with code {process.ExitCode}:\n{detail}");
            }

            if (await IsReadyAsync(url, ct).ConfigureAwait(false))
            {
                var state = new LocalServerState(url.ToString().TrimEnd('/'), port, LocalProjectId, apiKey, process.Id);
                await WriteStateAsync(statePath, state, ct).ConfigureAwait(false);
                return new LocalServerSession(url, LocalProjectId, apiKey, localData, StartedByUs: true, Reused: false, Process: process);
            }

            await Task.Delay(150, ct).ConfigureAwait(false);
        }

        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
        }

        process.Dispose();
        return new HostingError(503, "server_unavailable", "Timed out waiting for the local TerraScale server to become ready.");
    }

    private static (string FileName, string[] Arguments)? FindServerLaunch(string projectDirectory)
    {
        var overrideBin = Environment.GetEnvironmentVariable("TS_SERVER_BIN");
        if (!string.IsNullOrWhiteSpace(overrideBin) && File.Exists(overrideBin))
        {
            return (overrideBin, ["local"]);
        }

        foreach (var root in new[] { projectDirectory, Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var script = FindUpwards(root, Path.Combine("scripts", "local-server.sh"));
            if (script is not null)
            {
                return ("/usr/bin/env", ["bash", script]);
            }
        }

        var nextToCli = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "TerraScale.Server.exe" : "TerraScale.Server");
        if (File.Exists(nextToCli))
        {
            return (nextToCli, ["local"]);
        }

        var cached = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".cache",
            "terrascale",
            "local-server",
            OperatingSystem.IsWindows() ? "TerraScale.Server.exe" : "TerraScale.Server");
        if (File.Exists(cached))
        {
            return (cached, ["local"]);
        }

        foreach (var candidate in new[] { "terrascale-server", "TerraScale.Server" })
        {
            var resolved = FindOnPath(candidate);
            if (resolved is not null)
            {
                return (resolved, ["local"]);
            }
        }

        return null;
    }

    private static string? FindUpwards(string start, string relativePath)
    {
        var current = new DirectoryInfo(Path.GetFullPath(start));
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, relativePath);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            current = current.Parent;
        }

        return null;
    }

    private static string? FindOnPath(string name)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv))
        {
            return null;
        }

        var exeName = OperatingSystem.IsWindows() && !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? name + ".exe"
            : name;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, exeName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static async ValueTask<bool> IsReadyAsync(Uri endpoint, CancellationToken ct)
    {
        try
        {
            var ready = new Uri(endpoint, "/ready");
            using var response = await HealthClient.GetAsync(ready, ct).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private static async ValueTask<LocalServerState?> TryReadStateAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            return JsonSerializer.Deserialize<LocalServerState>(bytes, Program.CompactJson);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }

    private static async ValueTask WriteStateAsync(string path, LocalServerState state, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(state, Program.CompactJson);
        await File.WriteAllBytesAsync(path, bytes, ct).ConfigureAwait(false);
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch (IOException)
            {
            }
        }
    }
}
