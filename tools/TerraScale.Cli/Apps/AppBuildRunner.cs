using System.Diagnostics;
using System.Security.Cryptography;
using TerraScale.Hosting;

namespace TerraScale.Cli.Apps;

internal sealed record AppModuleArtifact(string FullPath, long Bytes, string Sha256);

internal readonly union AppModuleArtifactResult(AppModuleArtifact, HostingError);

internal sealed record AppBuildStepResult(int ExitCode, TimeSpan Elapsed, string Output);

internal static class AppBuildRunner
{
    private static readonly byte[] ComponentMagic = [0x00, 0x61, 0x73, 0x6d, 0x0d, 0x00, 0x01, 0x00];

    internal static async ValueTask<AppBuildStepResult> RunAsync(
        string workingDirectory,
        string command,
        bool streamOutput,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var started = Stopwatch.GetTimestamp();
        var startInfo = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe")
            : new ProcessStartInfo("/bin/sh", ["-c", command]);
        startInfo.WorkingDirectory = workingDirectory;
        startInfo.RedirectStandardOutput = !streamOutput;
        startInfo.RedirectStandardError = !streamOutput;
        startInfo.UseShellExecute = false;

        if (environment is not null)
        {
            startInfo.Environment.Clear();
            foreach (var pair in environment)
            {
                startInfo.Environment[pair.Key] = pair.Value;
            }
        }
        if (OperatingSystem.IsWindows())
        {
            startInfo.Arguments = $"/d /s /c \"{AppBuildWindows.Translate(workingDirectory, command, startInfo.Environment)}\"";
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                return new AppBuildStepResult(1, Stopwatch.GetElapsedTime(started), $"Failed to start build command: {command}");
            }

            if (streamOutput)
            {
                await process.WaitForExitAsync(ct).ConfigureAwait(false);
                return new AppBuildStepResult(process.ExitCode, Stopwatch.GetElapsedTime(started), "");
            }

            var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            var combined = string.IsNullOrEmpty(stderr) ? stdout : string.IsNullOrEmpty(stdout) ? stderr : $"{stdout}\n{stderr}";
            return new AppBuildStepResult(process.ExitCode, Stopwatch.GetElapsedTime(started), combined.TrimEnd());
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (InvalidOperationException)
            {
            }

            throw;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        {
            return new AppBuildStepResult(1, Stopwatch.GetElapsedTime(started), $"Failed to run build command '{command}': {ex.Message}");
        }
    }

    internal static async ValueTask<AppModuleArtifactResult> ValidateModuleAsync(string fullPath, CancellationToken ct)
    {
        if (!File.Exists(fullPath))
        {
            return HostingError.Invalid($"WebAssembly module '{fullPath}' was not found. Check \"component\" in {AppProjectLoader.ManifestFileName} or your build command.");
        }

        var info = new FileInfo(fullPath);
        if (info.Length == 0)
        {
            return HostingError.Invalid($"WebAssembly module '{fullPath}' is empty.");
        }

        if (info.Length > AppPlatformLimits.MaxModuleBytes)
        {
            return HostingError.Invalid($"WebAssembly module '{fullPath}' is {AppCliOutput.FormatBytes(info.Length)}, exceeding the {AppCliOutput.FormatBytes(AppPlatformLimits.MaxModuleBytes)} limit.");
        }

        var header = new byte[8];
        int read;
        string sha256;
        await using (var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true))
        {
            read = await stream.ReadAsync(header.AsMemory(), ct).ConfigureAwait(false);
            stream.Position = 0;
            sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
        }

        if (read < 8 || !AppReleaseDigest.HasCoreWasmMagic(header))
        {
            if (read >= 8 && header.AsSpan().SequenceEqual(ComponentMagic))
            {
                return HostingError.Invalid($"'{fullPath}' is a WebAssembly component (magic 00 61 73 6d 0d 00 01 00). TerraScale ABI v2 accepts core WebAssembly modules only (00 61 73 6d 01 00 00 00).");
            }

            var hex = Convert.ToHexStringLower(header.AsSpan(0, read));
            return HostingError.Invalid($"'{fullPath}' is not a valid core WebAssembly module (header {hex}; expected 0061736d01000000).");
        }

        return new AppModuleArtifact(fullPath, info.Length, sha256);
    }
}
