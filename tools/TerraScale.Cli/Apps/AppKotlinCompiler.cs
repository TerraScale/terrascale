using System.Diagnostics;
using System.Globalization;

namespace TerraScale.Cli.Apps;

internal sealed class AppKotlinCompiler(string directory) : IDisposable
{
    internal const string Command = "bash vendor/guest-kotlin/build.sh Main.kt dist/app.wasm --resident";
    private Process? _process;

    internal async ValueTask<AppBuildStepResult> BuildAsync(CancellationToken ct)
    {
        var start = Stopwatch.GetTimestamp();
        try
        {
            if (_process is null || _process.HasExited)
            {
                _process?.Dispose();
                _process = null;
                var info = new ProcessStartInfo("bash", ["vendor/guest-kotlin/build.sh", "Main.kt", "dist/app.wasm", "--resident"])
                {
                    WorkingDirectory = directory,
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                };
                info.Environment["TS_COMPILER_PARENT"] = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
                _process = Process.Start(info);
            }

            if (_process is { } process)
            {
                await process.StandardInput.WriteLineAsync("build".AsMemory(), ct).ConfigureAwait(false);
                while (await process.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
                {
                    if (line is "ts-build-ok" or "ts-build-failed")
                    {
                        return new AppBuildStepResult(line == "ts-build-ok" ? 0 : 1, Stopwatch.GetElapsedTime(start), "");
                    }
                    Console.Error.WriteLine(line);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Console.Error.WriteLine(ex.Message);
        }
        Dispose();
        return new AppBuildStepResult(1, Stopwatch.GetElapsedTime(start), "Kotlin compiler stopped. Save to restart it.");
    }

    public void Dispose()
    {
        if (_process is not { } process)
        {
            return;
        }
        _process = null;
        using (process)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.StandardInput.Close();
                    if (!process.WaitForExit(1500))
                    {
                        process.Kill(entireProcessTree: true);
                        process.WaitForExit(3000);
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
            {
                Console.Error.WriteLine(ex.Message);
            }
        }
    }
}
