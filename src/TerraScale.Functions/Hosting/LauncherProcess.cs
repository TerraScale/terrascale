using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace TerraScale.Functions.Hosting;

public sealed partial class LauncherProcess(FunctionsSettings settings, TimeProvider time, ILogger<LauncherProcess> logger) : BackgroundService
{
    private static readonly TimeSpan MinimumBackoff = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaximumBackoff = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SteadyRun = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(3);
    private const int MaxLineLength = 512;

    private readonly TaskCompletionSource wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? problem;
    private string? lastLine;

    public string? Problem => Volatile.Read(ref problem);

    public bool Started => wake.Task.IsCompleted;

    public void EnsureStarted() => _ = wake.TrySetResult();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        switch (settings.Socket)
        {
            case SocketFolderRefused refused:
                Volatile.Write(ref problem, refused.Problem);
                LogNoFolder(logger, refused.Problem);
                return;
            case SocketFolderReady ready:
                if (settings.LazyStart)
                {
                    try
                    {
                        await wake.Task.WaitAsync(stoppingToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                }
                else
                {
                    _ = wake.TrySetResult();
                }

                await SuperviseAsync(ready.SocketPath, stoppingToken).ConfigureAwait(false);
                return;
        }
    }

    private async Task SuperviseAsync(string socketPath, CancellationToken stoppingToken)
    {
        var backoff = MinimumBackoff;
        while (!stoppingToken.IsCancellationRequested)
        {
            var started = time.GetTimestamp();
            var exit = await RunOnceAsync(socketPath, stoppingToken).ConfigureAwait(false);
            if (stoppingToken.IsCancellationRequested)
            {
                return;
            }

            backoff = time.GetElapsedTime(started) >= SteadyRun ? MinimumBackoff : backoff;
            Volatile.Write(ref problem, $"the functions launcher exited with {exit}{(lastLine is { } line ? ": " + line : "")}");
            LogExited(logger, exit, backoff.TotalSeconds);
            try
            {
                await Task.Delay(backoff, time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            backoff = TimeSpan.FromTicks(Math.Min(MaximumBackoff.Ticks, backoff.Ticks * 2));
        }
    }

    private async Task<string> RunOnceAsync(string socketPath, CancellationToken stoppingToken)
    {
        var start = new ProcessStartInfo(settings.RunnerPath)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(settings.RunnerPath) ?? "/",
        };
        foreach (var argument in Arguments(socketPath))
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment.Clear();
        if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } root)
        {
            start.Environment["DOTNET_ROOT"] = root;
        }

        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start())
            {
                return "no process";
            }
        }
        catch (Win32Exception error)
        {
            lastLine = $"{settings.RunnerPath} could not be started: {error.Message}";
            return "a start failure";
        }

        lastLine = null;
        LogStarted(logger, process.Id);
        var errors = Task.Run(() => ForwardAsync(process.StandardError), CancellationToken.None);
        var output = Task.Run(() => DrainAsync(process.StandardOutput), CancellationToken.None);
        try
        {
            await process.WaitForExitAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await StopLauncherAsync(process).ConfigureAwait(false);
        }

        _ = await Task.WhenAny(Task.WhenAll(errors, output), Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None)).ConfigureAwait(false);
        return process.ExitCode >= 128 ? $"signal {process.ExitCode - 128}" : $"code {process.ExitCode}";
    }

    private IEnumerable<string> Arguments(string socketPath)
    {
        yield return "launch";
        yield return "--socket";
        yield return socketPath;
        yield return "--until-stdin-closes";
        var memoryMib = settings.LauncherMemoryBytes > 0
            ? Math.Max(64, settings.LauncherMemoryBytes / ContainerResources.BytesPerMebibyte)
            : 0;
        if (memoryMib > 0)
        {
            yield return "--container-memory-mib";
            yield return memoryMib.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        if (settings.ContainerCpuMilli > 0)
        {
            yield return "--container-cpu-milli";
            yield return settings.ContainerCpuMilli.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        if (settings.MaxRunners > 0)
        {
            yield return "--max-runners";
            yield return settings.MaxRunners.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        yield return "--spares";
        yield return settings.SparesPerLanguage.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (settings.TestEngine && !settings.Production)
        {
            yield return "--round-trip-engine";
            yield return "--test-container";
        }
    }

    private static async Task StopLauncherAsync(Process process)
    {
        try
        {
            process.StandardInput.Close();
            using var grace = new CancellationTokenSource(StopGrace);
            await process.WaitForExitAsync(grace.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            process.Kill(true);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (IOException)
        {
            process.Kill(true);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task ForwardAsync(StreamReader reader)
    {
        while (await reader.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
        {
            var clipped = line.Length > MaxLineLength ? line[..MaxLineLength] : line;
            lastLine = clipped;
            LogLine(logger, clipped);
        }
    }

    private static async Task DrainAsync(StreamReader reader)
    {
        var buffer = new char[1024];
        while (await reader.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false) > 0)
        {
        }
    }

    [LoggerMessage(EventId = 8520, Level = LogLevel.Information, Message = "Functions launcher started as process {Pid}")]
    private static partial void LogStarted(ILogger logger, int pid);

    [LoggerMessage(EventId = 8521, Level = LogLevel.Warning, Message = "Functions launcher exited with {Exit}; it starts again in {Seconds} s")]
    private static partial void LogExited(ILogger logger, string exit, double seconds);

    [LoggerMessage(EventId = 8522, Level = LogLevel.Information, Message = "Functions launcher: {Line}")]
    private static partial void LogLine(ILogger logger, string line);

    [LoggerMessage(EventId = 8523, Level = LogLevel.Critical, Message = "Functions stay unavailable on this server: {Problem}")]
    private static partial void LogNoFolder(ILogger logger, string problem);
}
