using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TerraScale.Functions.Protocol;
using TerraScale.Functions.Runner;

namespace TerraScale.Functions.Hosting;

public sealed partial class FunctionsSupervisor(
    FunctionsSettings settings,
    LauncherProcess launcher,
    LauncherLink link,
    LocalRunnerPool pool,
    TimeProvider time,
    ILogger<FunctionsSupervisor> logger) : BackgroundService
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(1);
    private readonly TaskCompletionSource wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource readyOnce = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void EnsureStarted()
    {
        launcher.EnsureStarted();
        _ = wake.TrySetResult();
    }

    public async ValueTask<bool> WaitReadyAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        EnsureStarted();
        if (pool.Health.Ready)
        {
            return true;
        }

        try
        {
            await readyOnce.Task.WaitAsync(timeout, time, cancellationToken).ConfigureAwait(false);
            return pool.Health.Ready;
        }
        catch (TimeoutException)
        {
            return pool.Health.Ready;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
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
            launcher.EnsureStarted();
            _ = wake.TrySetResult();
        }

        link.Start();
        long checkedGeneration = 0;
        var nextCanary = DateTimeOffset.MinValue;
        using var timer = new PeriodicTimer(CheckInterval, time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                var generation = link.Generation;
                if (!link.Connected || (generation == checkedGeneration && time.GetUtcNow() < nextCanary))
                {
                    continue;
                }

                var report = await RunCanaryAsync(generation, stoppingToken).ConfigureAwait(false);
                pool.Canary = report;
                if (report.Passed)
                {
                    _ = readyOnce.TrySetResult();
                }

                checkedGeneration = generation;
                nextCanary = time.GetUtcNow() + (report.Passed ? settings.CanaryInterval : TimeSpan.FromMinutes(1));
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async ValueTask<CanaryReport> RunCanaryAsync(long generation, CancellationToken cancellationToken)
    {
        var targets = new CanaryMessage(settings.CanaryFiles, [Environment.ProcessId], settings.CanaryAddresses);
        var result = await link.CanaryAsync(targets, settings.CanaryTimeout, cancellationToken).ConfigureAwait(false);
        if (result is null)
        {
            LogCanaryMissing(logger);
            return new CanaryReport(false, generation, time.GetUtcNow(), [new CanaryFinding("self-test", false, "the functions launcher did not answer the self-test")]);
        }

        var findings = result.Probes.Select(static probe => new CanaryFinding(probe.Probe, probe.Blocked, probe.Detail)).ToArray();
        var passed = result.Passed && findings.Length > 0 && findings.All(static finding => finding.Blocked);
        if (passed)
        {
            LogCanaryPassed(logger, findings.Length);
        }
        else
        {
            foreach (var finding in findings.Where(static finding => !finding.Blocked))
            {
                LogCanaryOpen(logger, finding.Probe, finding.Detail);
            }

            LogCanaryFailed(logger);
        }

        return new CanaryReport(passed, generation, time.GetUtcNow(), findings);
    }

    [LoggerMessage(EventId = 8510, Level = LogLevel.Information, Message = "Functions self-test passed: {Count} probes blocked")]
    private static partial void LogCanaryPassed(ILogger logger, int count);

    [LoggerMessage(EventId = 8511, Level = LogLevel.Critical, Message = "Functions self-test failed; functions stay unavailable on this server")]
    private static partial void LogCanaryFailed(ILogger logger);

    [LoggerMessage(EventId = 8512, Level = LogLevel.Critical, Message = "Functions self-test probe {Probe} was not blocked: {Detail}")]
    private static partial void LogCanaryOpen(ILogger logger, string probe, string detail);

    [LoggerMessage(EventId = 8513, Level = LogLevel.Critical, Message = "Functions self-test got no answer from the functions launcher; functions stay unavailable")]
    private static partial void LogCanaryMissing(ILogger logger);
}
