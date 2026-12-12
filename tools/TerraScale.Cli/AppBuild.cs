using System.ComponentModel;
using System.Diagnostics;
using TerraScale.Hosting;

namespace TerraScale.Cli;

internal static class AppBuild
{
    private static readonly string[] BuildEnvironment =
    [
        "PATH", "HOME", "USERPROFILE", "SystemRoot", "TEMP", "TMP", "TMPDIR", "DOTNET_ROOT", "DOTNET_CLI_HOME", "NUGET_PACKAGES",
        "CARGO_HOME", "RUSTUP_HOME",
    ];

    public static async ValueTask<AppBytesResult> PublishAsync(string directory, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var root = Path.GetFullPath(directory);
            var projects = Directory.EnumerateFiles(root, "*.csproj").Take(2).ToArray();
            if (projects.Length == 0 && File.Exists(Path.Combine(root, "Cargo.toml")))
            {
                return await PublishRustAsync(root, ct);
            }
            if (projects.Length != 1)
            {
                return HostingError.Invalid("Choose an app with one .csproj or a Rust Wasm project with Cargo.toml.");
            }

            var output = Directory.CreateDirectory(Path.Combine(root, "obj", "terrascale", Path.GetRandomFileName()));
            try
            {
                using var process = new Process
                {
                    StartInfo = BuildCommand(root, "dotnet", "publish", projects[0], "--configuration", "Release",
                        "--output", output.FullName, "--nologo", "--verbosity", "quiet", "--disable-build-servers"),
                };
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

                return await ReadAsync(components[0].FullName, ct);
            }
            finally
            {
                output.Delete(recursive: true);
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

    internal static string PreviewPath(string directory) => Path.Combine(directory, "bin", "preview", "app.wasm");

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

    private static async ValueTask<AppBytesResult> PublishRustAsync(string root, CancellationToken ct)
    {
        const string target = "wasm32-unknown-unknown";
        var build = Path.Combine(root, "target", "terrascale");
        try
        {
            using var cargo = new Process
            {
                StartInfo = BuildCommand(root, "cargo", "build", "--release", "--lib", "--target", target, "--target-dir", build),
            };
            await RunPublishAsync(cargo, ct);
            if (cargo.ExitCode != 0)
            {
                return HostingError.Invalid($"Cargo build failed. Install the target using rustup target add {target}.");
            }
            var modules = Directory.GetFiles(Path.Combine(build, target, "release"), "*.wasm");
            if (modules.Length != 1)
            {
                return HostingError.Invalid("Expected one Rust cdylib Wasm module. Check Cargo.toml and clean target/terrascale.");
            }
            var output = Path.Combine(build, Path.GetRandomFileName() + ".wasm");
            try
            {
                using var tools = new Process
                {
                    StartInfo = BuildCommand(root, "wasm-tools", "component", "new", modules[0], "-o", output),
                };
                await RunPublishAsync(tools, ct);
                return tools.ExitCode == 0 ? await ReadAsync(output, ct)
                    : HostingError.Invalid("Could not create a component. Check the application's WIT bindings.");
            }
            finally
            {
                File.Delete(output);
            }
        }
        catch (Win32Exception)
        {
            return HostingError.Invalid("Install Rust and wasm-tools (cargo install wasm-tools --locked) and put both on PATH.");
        }
    }

    private static ProcessStartInfo BuildCommand(string root, string executable, params string[] args)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in args)
        {
            start.ArgumentList.Add(argument);
        }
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
                Console.Error.WriteLine("Could not stop the entire build process tree.");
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
