using System.ComponentModel;
using System.Diagnostics;
using TerraScale.Hosting;

namespace TerraScale.Cli;

internal static class AppBuild
{
    private static readonly string[] BuildEnvironment =
    [
        "PATH", "HOME", "USERPROFILE", "SystemRoot", "TEMP", "TMP", "TMPDIR", "DOTNET_ROOT", "DOTNET_CLI_HOME", "NUGET_PACKAGES",
        "DOTNET_PROCESSOR_COUNT", "DOTNET_ROOT_X64", "DOTNET_ROOT_ARM64",
    ];

    public static async ValueTask<AppBuildResult> PublishAsync(string directory, bool rebuild, bool sharedCompiler, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var root = Path.GetFullPath(directory);
            var projects = Directory.EnumerateFiles(root, "*.csproj").Take(2).ToArray();
            if (projects.Length != 1)
            {
                return HostingError.Invalid("The app directory must contain exactly one .csproj file.");
            }

            var toolchain = await ToolchainAsync(root, ct);
            if (toolchain is null)
            {
                return HostingError.Invalid("Could not run dotnet --version. Check that the .NET SDK in global.json is installed and on PATH.");
            }

            var sources = await AppSources.FingerprintAsync(root, ct);
            var cache = BuildStore.CacheDirectory(root);
            if (!rebuild && await BuildStore.ReadAsync(cache, ct) is StampedComponent { Stamp: var cached } hit && cached.Matches(toolchain, sources))
            {
                return new AppBuildOutput(hit.Component, cached, Cached: true);
            }

            var output = Directory.CreateDirectory(Path.Combine(root, "obj", "terrascale", Path.GetRandomFileName()));
            try
            {
                using var process = new Process { StartInfo = PublishCommand(root, projects[0], output.FullName, sharedCompiler) };
                await RunPublishAsync(process, ct);
                if (process.ExitCode != 0)
                {
                    return HostingError.Invalid($"dotnet publish failed with exit code {process.ExitCode}.");
                }

                var components = output.EnumerateFiles("*.wasm").Take(2).ToArray();
                if (components.Length != 1)
                {
                    return HostingError.Invalid("Expected dotnet publish to produce one .wasm component.");
                }

                return BrowserAssets.Attach(root, await ReadAsync(components[0].FullName, ct)) switch
                {
                    byte[] bytes => await StampAsync(bytes),
                    HostingError error => error,
                };
            }
            finally
            {
                output.Delete(recursive: true);
            }

            async Task<AppBuildResult> StampAsync(byte[] bytes)
            {
                if (await AppSources.FingerprintAsync(root, ct) != sources)
                {
                    return new AppBuildOutput(bytes, null, Cached: false);
                }

                var stamp = new BuildStamp(BuildStamp.CurrentFormat, CliInfo.Version, CliInfo.Sdk, toolchain, sources,
                    AppBundles.Digest(bytes), bytes.LongLength, TimeProvider.System.GetUtcNow());
                try
                {
                    await BuildStore.WriteAsync(cache, bytes, stamp, ct);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine($"Could not cache the build. {error.Message}");
                }

                return new AppBuildOutput(bytes, stamp, Cached: false);
            }
        }
        catch (Win32Exception)
        {
            return HostingError.Invalid("Could not start dotnet publish. Check that the .NET SDK is installed and on PATH.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            ct.ThrowIfCancellationRequested();
            return HostingError.Invalid($"Could not publish the app. {error.Message}");
        }
    }

    private static async Task<string?> ToolchainAsync(string root, CancellationToken ct)
    {
        var start = Command(root);
        start.ArgumentList.Add("--version");
        using var process = new Process { StartInfo = start };
        process.Start();
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        var version = (await stdout).Trim();
        await stderr;
        return process.ExitCode == 0 && version.Length is > 0 and < 64 ? version : null;
    }

    internal static async Task SaveAsync(string file, byte[] bytes, CancellationToken ct)
    {
        var output = Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        var temporary = Path.Combine(output.FullName, Path.GetRandomFileName());
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                await stream.WriteAsync(bytes, ct);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, file, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public static async ValueTask<AppBytesResult> ReadAsync(string file, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
            var length = stream.Length;
            if (length is < 1 or > HostingLimits.MaxComponentBytes)
            {
                return HostingError.Invalid($"The component must be between 1 and {HostingLimits.MaxComponentBytes} bytes.");
            }

            var bytes = new byte[length];
            await stream.ReadExactlyAsync(bytes, ct);
            if (!bytes.AsSpan().StartsWith("\0asm\r\0\u0001\0"u8))
            {
                return HostingError.Invalid("Expected a WebAssembly component.");
            }

            return bytes;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return HostingError.Invalid($"Could not read the app component. {error.Message}");
        }
    }

    private static ProcessStartInfo PublishCommand(string root, string project, string output, bool sharedCompiler)
    {
        var start = Command(root);
        foreach (var argument in (string[])["publish", project, "--configuration", "Release", "--output", output,
            "--nologo", "--verbosity", "quiet", sharedCompiler ? "-nodeReuse:false" : "--disable-build-servers"])
        {
            start.ArgumentList.Add(argument);
        }

        return start;
    }

    private static ProcessStartInfo Command(string root)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment.Clear();
        foreach (var name in BuildEnvironment)
        {
            if (Environment.GetEnvironmentVariable(name) is { } value)
            {
                start.Environment[name] = value;
            }
        }

        start.Environment["DOTNET_NOLOGO"] = "1";
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
        return start;
    }

    private static async Task RunPublishAsync(Process process, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        process.Start();
        var stdout = DiagnosticsAsync(process.StandardOutput, ct);
        var stderr = DiagnosticsAsync(process.StandardError, ct);
        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            try
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception or AggregateException)
            {
                Console.Error.WriteLine("Could not stop the entire dotnet publish process tree.");
            }

            throw;
        }

        var diagnostics = await Task.WhenAll(stdout, stderr);
        if (process.ExitCode != 0)
        {
            foreach (var message in diagnostics)
            {
                if (!string.IsNullOrWhiteSpace(message))
                {
                    Console.Error.WriteLine(message.TrimEnd());
                }
            }
        }
    }

    private static async Task<string> DiagnosticsAsync(StreamReader reader, CancellationToken ct)
    {
        var buffer = new char[4096];
        var count = await reader.ReadBlockAsync(buffer, ct);
        if (count == buffer.Length)
        {
            await reader.BaseStream.CopyToAsync(Stream.Null, ct);
        }

        return new string(buffer, 0, count);
    }
}
