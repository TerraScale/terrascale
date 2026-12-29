using System.Collections.Concurrent;
using System.Threading.Channels;
using TerraScale.Functions.Model;
using TerraScale.Functions.Runtime;

namespace TerraScale.Server.Features.Functions;

public sealed partial class FunctionPreparation(
    FunctionStore store,
    FunctionArtifacts artifacts,
    FunctionEngines engines,
    IServiceProvider services,
    TimeProvider time,
    ILogger<FunctionPreparation> logger) : BackgroundService
{
    public static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(15);
    public static readonly int MaxPrepared = TerraScale.Functions.Hosting.ContainerResources.PreparedMaxCount(TerraScale.Functions.Hosting.ContainerResources.MemoryLimitBytes());
    public static readonly long MaxPreparedBytes = TerraScale.Functions.Hosting.ContainerResources.PreparedMaxBytes(TerraScale.Functions.Hosting.ContainerResources.MemoryLimitBytes());

    private readonly Channel<string> pending = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ConcurrentDictionary<string, PreparedEntry> prepared = new(StringComparer.Ordinal);
    private long preparedBytes;

    public async ValueTask<FunctionResult<VersionRecord>> CheckAsync(VersionRecord version, FunctionArtifact artifact, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(version);
        var checked_ = await RunChecksAsync(version, artifact, cancellationToken);
        if (await SaveAsync(checked_, cancellationToken) is StoreFailed failed)
        {
            return FunctionProblem.Storage(failed);
        }

        if (checked_.State == "preparing")
        {
            _ = pending.Writer.TryWrite(checked_.Id);
        }

        return checked_;
    }

    public async ValueTask<FunctionResult<PreparedFunction>> PreparedAsync(VersionRecord version, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(version);
        if (prepared.TryGetValue(version.Id, out var entry))
        {
            entry.Touch();
            return entry.Prepared;
        }

        if (version.State != "ready")
        {
            return FunctionProblem.Conflict("version_not_ready", $"Version {version.Number} is {version.State} and cannot run.");
        }

        var language = FunctionNames.Language(version.Language) ?? FunctionLanguage.JavaScript;
        if (engines.For(language) is not { } engine)
        {
            return Unavailable("functions are not running on this server");
        }

        var artifact = await artifacts.LoadAsync(version, cancellationToken);
        if (artifact is not FunctionArtifact loaded)
        {
            return artifact switch
            {
                StoreFailed failed => Unavailable(failed.Message),
                FunctionArtifact => Unavailable("the artifact could not be read"),
            };
        }

        var outcome = await engine.PrepareAsync(loaded, version.ProjectId, FunctionBudgets.Prepare, cancellationToken);
        return outcome switch
        {
            PreparedFunction ready => Remember(version.Id, ready),
            FunctionBusy busy => new FunctionProblem(StatusCodes.Status503ServiceUnavailable, "functions_busy", "The server is preparing too many functions right now.", busy.RetryAfter),
            FunctionBuildFailed failed => new FunctionProblem(StatusCodes.Status503ServiceUnavailable, "functions_unavailable",
                "The version could not be prepared on this server: " + string.Join("; ", failed.Diagnostics.Select(static diagnostic => diagnostic.Message)), TimeSpan.FromSeconds(5)),
            FunctionPrepareUnavailable unavailable => new FunctionProblem(StatusCodes.Status503ServiceUnavailable, "functions_unavailable",
                "The version could not be prepared on this server right now: " + unavailable.Reason, unavailable.RetryAfter),
        };
    }

    public void Forget(string versionId)
    {
        if (prepared.TryRemove(versionId, out var entry))
        {
            _ = Interlocked.Add(ref preparedBytes, -entry.SizeBytes);
            entry.Prepared.Dispose();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(2), time, stoppingToken).ConfigureAwait(false);
        await ResumeAsync(stoppingToken).ConfigureAwait(false);
        using var sweep = new PeriodicTimer(TimeSpan.FromSeconds(30), time);
        var sweeping = SweepAsync(sweep, stoppingToken);
        await foreach (var id in pending.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await PrepareOneAsync(id, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                LogPrepareFault(logger, error.GetType().Name);
            }
        }

        await sweeping.ConfigureAwait(false);
    }

    private async Task SweepAsync(PeriodicTimer timer, CancellationToken stoppingToken)
    {
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await ResumeAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async ValueTask ResumeAsync(CancellationToken cancellationToken)
    {
        if (await store.ListTaggedAsync<VersionRecord>(FunctionStore.Versions, "preparing", 200, cancellationToken) is StorePage<VersionRecord> page)
        {
            var now = time.GetUtcNow();
            foreach (var version in page.Items.Where(version => version.RetryAt is null || version.RetryAt <= now))
            {
                _ = pending.Writer.TryWrite(version.Id);
            }
        }
    }

    private async ValueTask PrepareOneAsync(string id, CancellationToken cancellationToken)
    {
        if (await store.GetAsync<VersionRecord>(FunctionStore.Versions, id, cancellationToken) is not VersionRecord version
            || version.State != "preparing"
            || version.RetryAt > time.GetUtcNow())
        {
            return;
        }

        var loaded = await artifacts.LoadAsync(version, cancellationToken);
        if (loaded is not FunctionArtifact artifact)
        {
            _ = await SaveAsync(version with { RetryAt = time.GetUtcNow().AddSeconds(10) }, cancellationToken);
            return;
        }

        if (!version.ChecksPassed)
        {
            version = await RunChecksAsync(version, artifact, cancellationToken);
            if (version.State != "preparing" || !version.ChecksPassed)
            {
                _ = await SaveAsync(version, cancellationToken);
                return;
            }
        }

        var language = FunctionNames.Language(version.Language) ?? FunctionLanguage.JavaScript;
        if (engines.For(language) is not { } engine)
        {
            _ = await SaveAsync(version with { RetryAt = time.GetUtcNow().AddSeconds(15) }, cancellationToken);
            return;
        }

        if (services.GetService<TerraScale.Functions.Hosting.FunctionsSupervisor>() is { } supervisor
            && await supervisor.WaitReadyAsync(TimeSpan.FromSeconds(15), cancellationToken))
        {
            services.GetService<TerraScale.Functions.Capacity.CapacityController>()?.RefreshNow();
        }

        var outcome = await engine.PrepareAsync(artifact, version.ProjectId, FunctionBudgets.Prepare, cancellationToken);
        var next = outcome switch
        {
            PreparedFunction ready => Compare(version with { PrepareUnavailable = null }, ready),
            FunctionBusy busy => version with { RetryAt = time.GetUtcNow() + Clamp(busy.RetryAfter) },
            FunctionBuildFailed failed => version with { State = "rejected", Diagnostics = [.. version.Diagnostics, .. failed.Diagnostics.Select(Diagnostic)], RetryAt = null },
            FunctionPrepareUnavailable unavailable => Unprepared(version, unavailable),
        };
        _ = await SaveAsync(next, cancellationToken);
    }

    private VersionRecord Unprepared(VersionRecord version, FunctionPrepareUnavailable unavailable)
    {
        List<PrepareAttemptRecord> attempts = [.. version.PrepareUnavailable ?? [], new PrepareAttemptRecord(unavailable.Code, unavailable.Reason)];
        if (attempts.Count < FunctionPrepareUnavailable.MaxInARow)
        {
            return version with { PrepareUnavailable = attempts, RetryAt = time.GetUtcNow() + Clamp(unavailable.RetryAfter) };
        }

        var fault = FunctionPrepareUnavailable.RunnerFault([.. attempts.Select(static attempt => new FunctionPrepareUnavailable(attempt.Code, attempt.Reason, TimeSpan.Zero))]);
        return version with { State = "rejected", Diagnostics = [.. version.Diagnostics, .. fault.Diagnostics.Select(Diagnostic)], RetryAt = null, PrepareUnavailable = null };
    }

    private VersionRecord Compare(VersionRecord version, PreparedFunction ready)
    {
        var problems = new List<DiagnosticRecord>();
        switch (ManifestReader.Read(ready.ManifestJson.Span))
        {
            case FunctionManifest manifest:
                var declared = version.Handlers.ToDictionary(static handler => handler.Name, static handler => handler.Trigger, StringComparer.Ordinal);
                var found = manifest.Handlers.ToDictionary(static handler => handler.Name, static handler => TriggerName(handler.Trigger), StringComparer.Ordinal);
                foreach (var (name, trigger) in declared)
                {
                    if (!found.TryGetValue(name, out var actual))
                    {
                        problems.Add(new DiagnosticRecord("error", "manifest_mismatch", $"the manifest declares the handler {name}, but the code does not export it"));
                    }
                    else if (actual != trigger)
                    {
                        problems.Add(new DiagnosticRecord("error", "manifest_mismatch", $"the manifest declares {name} as a {trigger} handler, but the code declares a {actual} handler"));
                    }
                }

                foreach (var name in found.Keys.Where(name => !declared.ContainsKey(name)))
                {
                    problems.Add(new DiagnosticRecord("error", "manifest_mismatch", $"the code declares the handler {name}, which the manifest does not list"));
                }

                break;
            case ManifestInvalid invalid:
                problems.Add(new DiagnosticRecord("error", "manifest_mismatch", "the manifest read from the code is invalid: " + invalid.Message));
                break;
        }

        if (problems.Count > 0)
        {
            ready.Dispose();
            return version with { State = "rejected", Diagnostics = [.. version.Diagnostics, .. problems], RetryAt = null };
        }

        _ = Remember(version.Id, ready);
        return version with { State = "ready", RetryAt = null };
    }

    private async ValueTask<VersionRecord> RunChecksAsync(VersionRecord version, FunctionArtifact artifact, CancellationToken cancellationToken)
    {
        var language = FunctionNames.Language(version.Language) ?? FunctionLanguage.JavaScript;
        if (services.GetService(typeof(FunctionArtifactChecks)) is not FunctionArtifactChecks checks)
        {
            return version with { ChecksPassed = true };
        }

        foreach (var check in checks.For(language))
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(CheckTimeout);
            FunctionArtifactCheckOutcome outcome;
            try
            {
                outcome = await check.CheckAsync(artifact, limit.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                outcome = new FunctionCheckUnavailable("the artifact check took too long", TimeSpan.FromSeconds(10));
            }

            switch (outcome)
            {
                case FunctionArtifactAccepted:
                    continue;
                case FunctionBuildFailed failed:
                    return version with { State = "rejected", Diagnostics = [.. version.Diagnostics, .. failed.Diagnostics.Select(Diagnostic)], RetryAt = null, CheckAttempts = version.CheckAttempts + 1 };
                case FunctionCheckUnavailable unavailable:
                    return version with { RetryAt = time.GetUtcNow() + Clamp(unavailable.RetryAfter), CheckAttempts = version.CheckAttempts + 1 };
            }
        }

        return version with { ChecksPassed = true, RetryAt = null };
    }

    private async ValueTask<StoreWriteOutcome> SaveAsync(VersionRecord version, CancellationToken cancellationToken) =>
        await store.PutAsync(FunctionStore.Versions, version.Id, new StoreKeys(version.ProjectId, version.Function, version.State), version, cancellationToken);

    private PreparedFunction Remember(string versionId, PreparedFunction ready)
    {
        var size = Math.Max(0L, ready.ApproximateBytes);
        var created = new PreparedEntry(ready, size);
        var entry = prepared.GetOrAdd(versionId, created);
        if (ReferenceEquals(entry, created))
        {
            _ = Interlocked.Add(ref preparedBytes, size);
        }
        else
        {
            ready.Dispose();
        }

        if (prepared.Count > MaxPrepared || Interlocked.Read(ref preparedBytes) > MaxPreparedBytes)
        {
            foreach (var old in prepared.OrderBy(static pair => pair.Value.LastUsed).ToList())
            {
                if (prepared.Count <= MaxPrepared && Interlocked.Read(ref preparedBytes) <= MaxPreparedBytes)
                {
                    break;
                }

                if (old.Key == versionId && prepared.Count == 1)
                {
                    break;
                }

                Forget(old.Key);
            }
        }

        return entry.Prepared;
    }

    private static TimeSpan Clamp(TimeSpan retry) =>
        retry < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : retry > TimeSpan.FromMinutes(10) ? TimeSpan.FromMinutes(10) : retry;

    private static FunctionProblem Unavailable(string reason) =>
        new(StatusCodes.Status503ServiceUnavailable, "functions_unavailable", "Functions are unavailable on this server: " + reason, TimeSpan.FromSeconds(5));

    public static string TriggerName(HandlerTrigger trigger) => trigger switch
    {
        CallTrigger => "call",
        HttpTrigger => "http",
        ScheduleTrigger => "schedule",
        ChangeTrigger => "change",
        QueueTrigger => "queue",
        JobTrigger => "job",
    };

    public static DiagnosticRecord Diagnostic(FunctionDiagnostic diagnostic) => new(
        diagnostic.Severity switch
        {
            FunctionDiagnosticSeverity.Error => "error",
            FunctionDiagnosticSeverity.Warning => "warning",
            FunctionDiagnosticSeverity.Info => "info",
            _ => throw new ArgumentOutOfRangeException(nameof(diagnostic)),
        },
        diagnostic.Code,
        diagnostic.Message,
        diagnostic.Location?.File,
        diagnostic.Location?.Line,
        diagnostic.Location?.Column);

    [LoggerMessage(EventId = 9401, Level = LogLevel.Warning, Message = "Preparing a function version failed in the server with {Fault}")]
    private static partial void LogPrepareFault(ILogger logger, string fault);

    private sealed class PreparedEntry(PreparedFunction prepared, long sizeBytes)
    {
        private long lastUsed = Environment.TickCount64;

        public PreparedFunction Prepared { get; } = prepared;

        public long SizeBytes { get; } = sizeBytes;

        public long LastUsed => Interlocked.Read(ref lastUsed);

        public void Touch() => Interlocked.Exchange(ref lastUsed, Environment.TickCount64);
    }
}
