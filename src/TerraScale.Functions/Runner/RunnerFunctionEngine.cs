using System.Security.Cryptography;
using TerraScale.Functions.Host;
using TerraScale.Functions.Protocol;
using TerraScale.Functions.Runtime;

namespace TerraScale.Functions.Runner;

public sealed class RemotePreparedFunction(FunctionArtifact artifact, IReadOnlyList<string> exports, ReadOnlyMemory<byte> manifestJson, long approximateBytes) : PreparedFunction
{
    public FunctionArtifact Artifact { get; } = artifact;

    public override string Sha256 => Artifact.Sha256;

    public override long ApproximateBytes { get; } = approximateBytes;

    public override IReadOnlyList<string> Exports { get; } = exports;

    public override ReadOnlyMemory<byte> ManifestJson { get; } = manifestJson;

    protected override void Dispose(bool disposing)
    {
    }
}

public sealed class RunnerFunctionEngine(FunctionLanguage language, FunctionEngineDescription description, IRunnerPool pool, TimeProvider time) : IFunctionEngine
{
    private const int MaxUnstartedRunners = 3;
    private static readonly TimeSpan ReplyGrace = TimeSpan.FromSeconds(2);

    public FunctionLanguage Language => language;

    public string? RestartReason => null;

    public FunctionEngineDescription Describe() => description;

    public void Dispose()
    {
    }

    public async ValueTask<FunctionPrepareOutcome> PrepareAsync(FunctionArtifact artifact, string projectId, FunctionBudget budget, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        ArgumentNullException.ThrowIfNull(budget);
        if (Validate(artifact) is { } invalid)
        {
            return new FunctionBuildFailed([invalid]);
        }

        RunnerLease lease;
        try
        {
            lease = await pool.AcquireAsync(projectId, language, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new FunctionPrepareUnavailable("cancelled", "preparing the function was cancelled before it started", TimeSpan.FromSeconds(1));
        }

        return lease switch
        {
            RemoteRunner runner => await PrepareOnAsync(runner, artifact, projectId, budget, cancellationToken).ConfigureAwait(false),
            RunnerUnavailable { Code: "functions_unavailable" } unavailable => new FunctionPrepareUnavailable(unavailable.Code, unavailable.Reason, unavailable.RetryAfter),
            RunnerUnavailable unavailable => new FunctionBusy(unavailable.RetryAfter),
        };
    }

    private async ValueTask<FunctionPrepareOutcome> PrepareOnAsync(RemoteRunner runner, FunctionArtifact artifact, string projectId, FunctionBudget budget, CancellationToken cancellationToken)
    {
        try
        {
            if (!await LoadAsync(runner, artifact, cancellationToken).ConfigureAwait(false))
            {
                return new FunctionPrepareUnavailable("runner_lost", "the runner stopped before the function could be prepared", TimeSpan.FromSeconds(1));
            }

            var id = NewId();
            if (!await runner.SendAsync(Frame.Create(FrameKind.Prepare, 0, id, new PrepareMessage(artifact.Sha256, projectId, budget.ToWire(), [.. artifact.VerifiedPackageSha256.Order(StringComparer.Ordinal)])), cancellationToken).ConfigureAwait(false))
            {
                return new FunctionPrepareUnavailable("runner_lost", "the runner stopped before the function could be prepared", TimeSpan.FromSeconds(1));
            }

            var started = time.GetTimestamp();
            var frozen = 0L;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(budget.PrepareTime + ReplyGrace);
            while (true)
            {
                Frame frame;
                try
                {
                    frame = await runner.ReceiveAsync(deadline.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    runner.Stop();
                    return new FunctionPrepareUnavailable("cancelled", "preparing the function was cancelled", TimeSpan.FromSeconds(1));
                }
                catch (OperationCanceledException)
                {
                    runner.Stop();
                    return frozen > 0 || Throttled(runner)
                        ? new FunctionPrepareUnavailable("prepare_time", "the server was busy while the function was prepared", TimeSpan.FromSeconds(2))
                        : Failed("prepare_time", $"preparing the function took longer than {budget.PrepareTime.TotalSeconds:0.#} s");
                }

                switch (frame.Kind)
                {
                    case FrameKind.Prepared when frame.Id == id:
                        if (frame.Read<PreparedMessage>() is FrameHeaderValue<PreparedMessage> { Value.Retiring: true })
                        {
                            runner.Retire();
                        }

                        return Prepared(artifact, frame);
                    case FrameKind.Measured when frame.Id == id && frame.Read<MeasuredMessage>() is FrameHeaderValue<MeasuredMessage> measured && measured.Value.FrozenMilliseconds > frozen:
                        frozen = measured.Value.FrozenMilliseconds;
                        var remaining = budget.PrepareTime + ReplyGrace + TimeSpan.FromMilliseconds(frozen) - time.GetElapsedTime(started);
                        deadline.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
                        continue;
                    case FrameKind.Retiring:
                        return new FunctionBusy(TimeSpan.FromMilliseconds(100));
                    case FrameKind.Exited:
                        var exited = frame.Read<ExitedMessage>() is FrameHeaderValue<ExitedMessage> message ? message.Value : null;
                        return exited?.KilledFor switch
                        {
                            null => new FunctionPrepareUnavailable("runner_lost", "the runner stopped while preparing the function: " + Stopped(exited), TimeSpan.FromSeconds(1)),
                            { } name => RunnerKills.Parse(name) switch
                            {
                                RunnerKill.Deferred => new FunctionPrepareUnavailable("compile_deferred", "the server deferred background work while the function was prepared", TimeSpan.FromSeconds(5)),
                                RunnerKill.IdleCpu => new FunctionPrepareUnavailable("runner_lost", "the runner was stopped while preparing the function", TimeSpan.FromSeconds(1)),
                                RunnerKill.WallClock or RunnerKill.Cpu when frozen > 0 || Throttled(runner) => new FunctionPrepareUnavailable("prepare_time", "the server was busy while the function was prepared", TimeSpan.FromSeconds(2)),
                                { } kill => Failed("compile_" + RunnerKills.Name(kill), $"preparing the function exceeded its {RunnerKills.Name(kill).Replace('_', ' ')} limit"),
                                null => Failed("runner_fault", $"protocol violation: the functions container sent the unknown kill reason {name}"),
                            },
                        };
                    default:
                        continue;
                }
            }
        }
        finally
        {
            pool.Release(runner);
        }
    }

    public async ValueTask<FunctionRunOutcome> RunAsync(PreparedFunction prepared, FunctionInvocation invocation, IFunctionHost host, FunctionBudget budget, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(budget);
        if (prepared is not RemotePreparedFunction remote || remote.Artifact.Language != language)
        {
            return new FunctionFailed(new EngineFault("the prepared function belongs to another engine"), FunctionUsage.None, []);
        }

        var started = time.GetTimestamp();
        using var gate = new FunctionHostGate(host, budget, description.MaxConcurrentHostCalls);
        for (var runners = 0; runners <= MaxUnstartedRunners; runners++)
        {
            RunnerLease lease;
            try
            {
                lease = await pool.AcquireAsync(invocation.ProjectId, language, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return new FunctionFailed(new Cancelled("the invocation was cancelled before it started"), FunctionUsage.None, []);
            }

            switch (lease)
            {
                case RunnerUnavailable { Code: "functions_unavailable" } unavailable:
                    return new FunctionUnavailable(unavailable.Code, unavailable.Reason, unavailable.RetryAfter);
                case RunnerUnavailable unavailable:
                    return new FunctionBusy(unavailable.RetryAfter);
                case RemoteRunner runner:
                    if (await RunOnAsync(runner, remote, invocation, gate, budget, started, cancellationToken).ConfigureAwait(false) is ExchangeFinished finished)
                    {
                        return finished.Outcome;
                    }

                    break;
            }
        }

        return new FunctionBusy(TimeSpan.FromSeconds(1));
    }

    private async ValueTask<ExchangeResult> RunOnAsync(RemoteRunner runner, RemotePreparedFunction remote, FunctionInvocation invocation, FunctionHostGate gate, FunctionBudget budget, long started, CancellationToken cancellationToken)
    {
        pool.Track(runner, invocation);
        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (!await LoadAsync(runner, remote.Artifact, cancellationToken).ConfigureAwait(false))
                {
                    return new ExchangeNotStarted();
                }

                switch (await ExchangeAsync(runner, remote, invocation, gate, budget, started, cancellationToken).ConfigureAwait(false))
                {
                    case ExchangeFinished finished:
                        return finished;
                    case ExchangeMissing:
                        runner.Forget(remote.Sha256);
                        break;
                    case ExchangeNotStarted notStarted:
                        return notStarted;
                }
            }

            return Finished(new FunctionFailed(new EngineFault("the runner lost the module twice"), Usage(gate, started, 0), gate.Logs));
        }
        finally
        {
            pool.Release(runner);
        }
    }

    private async ValueTask<ExchangeResult> ExchangeAsync(RemoteRunner runner, RemotePreparedFunction prepared, FunctionInvocation invocation, FunctionHostGate gate, FunctionBudget budget, long started, CancellationToken cancellationToken)
    {
        var id = NewId();
        if (!await runner.SendAsync(Frame.Create(FrameKind.Run, 0, id, new RunMessage(prepared.Sha256, invocation.ToWire(), budget.ToWire())), cancellationToken).ConfigureAwait(false))
        {
            return new ExchangeNotStarted();
        }

        using var calls = new CancellationTokenSource();
        var cpu = 0L;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var backstop = budget.WallClock + ReplyGrace + ReplyGrace;
        var frozen = 0L;
        deadline.CancelAfter(backstop);
        using var grace = new CancellationTokenSource();
        var cancelled = false;
        var touched = false;
        try
        {
            while (true)
            {
                Frame frame;
                try
                {
                    frame = await runner.ReceiveAsync(cancelled ? grace.Token : deadline.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancelled && cancellationToken.IsCancellationRequested)
                {
                    cancelled = true;
                    grace.CancelAfter(ReplyGrace);
                    _ = await runner.SendAsync(Frame.Create(FrameKind.Cancel, 0, id, new CancelMessage("cancelled")), CancellationToken.None).ConfigureAwait(false);
                    continue;
                }
                catch (OperationCanceledException) when (cancelled)
                {
                    runner.Stop();
                    return Finished(new FunctionFailed(new Cancelled("the invocation was cancelled"), Usage(gate, started, cpu), gate.Logs));
                }
                catch (OperationCanceledException)
                {
                    runner.Stop();
                    return Finished(new FunctionFailed(new LimitExceeded("wall_clock", (long)budget.WallClock.TotalMilliseconds, (long)time.GetElapsedTime(started).TotalMilliseconds), Usage(gate, started, cpu), gate.Logs));
                }

                switch (frame.Kind)
                {
                    case FrameKind.HostCall when frame.Id == id:
                        touched = true;
                        _ = AnswerAsync(runner, frame, gate, calls.Token);
                        break;
                    case FrameKind.Log when frame.Id == id && frame.Read<LogMessage>() is FrameHeaderValue<LogMessage> line:
                        touched = true;
                        gate.Log(line.Value.FromWire());
                        break;
                    case FrameKind.Measured when frame.Id == id && frame.Read<MeasuredMessage>() is FrameHeaderValue<MeasuredMessage> measured:
                        cpu = measured.Value.CpuNanoseconds;
                        if (measured.Value.FrozenMilliseconds > frozen && !cancelled)
                        {
                            frozen = measured.Value.FrozenMilliseconds;
                            var remaining = backstop + TimeSpan.FromMilliseconds(frozen) - time.GetElapsedTime(started);
                            deadline.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
                        }

                        break;
                    case FrameKind.Retiring when !cancelled && !touched:
                        return new ExchangeNotStarted();
                    case FrameKind.Retiring when !cancelled:
                        runner.Stop();
                        return Finished(new FunctionFailed(new EngineFault("the runner retired after the invocation had called the host or logged, so its outcome is unknown") { OutcomeUnknown = true }, Usage(gate, started, cpu), gate.Logs));
                    case FrameKind.Done when frame.Id == id:
                        if (frame.Read<DoneMessage>() is not FrameHeaderValue<DoneMessage> done)
                        {
                            runner.Stop();
                            return Finished(new FunctionFailed(new EngineFault("the runner sent a malformed result"), Usage(gate, started, cpu), gate.Logs));
                        }

                        if (done.Value.Retiring)
                        {
                            runner.Retire();
                        }

                        if (done.Value.Outcome.Kind == "missing")
                        {
                            return new ExchangeMissing();
                        }

                        return Finished(cancelled
                            ? new FunctionFailed(new Cancelled("the invocation was cancelled"), Usage(gate, started, cpu), gate.Logs)
                            : OutcomeCodec.Decode(done.Value.Outcome, frame.Payload, Usage(gate, started, cpu), gate.Logs));
                    case FrameKind.Exited:
                        var exited = frame.Read<ExitedMessage>() is FrameHeaderValue<ExitedMessage> message ? message.Value : null;
                        if (!cancelled && !touched && exited is { KilledFor: null, Reason: "idle" or "recycled" or "unknown runner" or "retired" })
                        {
                            return new ExchangeNotStarted();
                        }

                        return Finished(cancelled
                            ? new FunctionFailed(new Cancelled("the invocation was cancelled"), Usage(gate, started, cpu), gate.Logs)
                            : Lost(gate, started, exited?.CpuNanoseconds ?? cpu, exited, budget, touched));
                    default:
                        break;
                }
            }
        }
        finally
        {
            await calls.CancelAsync().ConfigureAwait(false);
        }
    }

    private static async Task AnswerAsync(RemoteRunner runner, Frame frame, FunctionHostGate gate, CancellationToken cancellationToken)
    {
        if (frame.Read<HostCallMessage>() is not FrameHeaderValue<HostCallMessage> call)
        {
            runner.Stop();
            return;
        }

        HostCallResult result;
        try
        {
            result = await gate.CallAsync(call.Value.Op, frame.Payload, call.Value.Synchronous, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        var reply = result switch
        {
            HostCallAnswer answer => Frame.Create(FrameKind.HostReply, 0, frame.Id, new HostReplyMessage(call.Value.Call, true, false, null, null), answer.Json),
            HostCallRefused refused => Frame.Create(FrameKind.HostReply, 0, frame.Id, new HostReplyMessage(call.Value.Call, false, refused.LimitExceeded, refused.Kind, refused.Message)),
        };
        if (reply.Payload.Length + reply.Header.Length > FrameLimits.MaxBodyBytes(FrameKind.HostReply))
        {
            reply = Frame.Create(FrameKind.HostReply, 0, frame.Id, new HostReplyMessage(call.Value.Call, false, true, "response_size", "the host answer is larger than the frame limit"));
        }

        _ = await runner.SendAsync(reply, CancellationToken.None).ConfigureAwait(false);
    }

    private static async ValueTask<bool> LoadAsync(RemoteRunner runner, FunctionArtifact artifact, CancellationToken cancellationToken)
    {
        if (runner.Holds(artifact.Sha256))
        {
            return true;
        }

        var payload = new byte[artifact.Parts.Sum(static part => part.Bytes.Length)];
        var offset = 0;
        foreach (var part in artifact.Parts)
        {
            part.Bytes.Span.CopyTo(payload.AsSpan(offset));
            offset += part.Bytes.Length;
        }

        var parts = artifact.Parts.Select(static part => new PartWire(part.Name, part.Role, part.Bytes.Length, part.Sha256)).ToArray();
        var sent = await runner.SendAsync(Frame.Create(FrameKind.Load, 0, NewId(), new LoadMessage(artifact.Sha256, artifact.Language, parts, [.. artifact.VerifiedPackageSha256.Order(StringComparer.Ordinal)]), payload), cancellationToken).ConfigureAwait(false);
        if (sent)
        {
            runner.MarkLoaded(artifact.Sha256, 16);
        }

        return sent;
    }

    private FunctionUsage Usage(FunctionHostGate gate, long started, long cpuNanoseconds) =>
        new(time.GetElapsedTime(started), TimeSpan.FromTicks(cpuNanoseconds / 100), null, gate.HostCalls, 0, 0, 0, gate.LogBytes);

    private FunctionFailed Lost(FunctionHostGate gate, long started, long cpuNanoseconds, ExitedMessage? exited, FunctionBudget budget, bool touched)
    {
        var usage = Usage(gate, started, cpuNanoseconds);
        if (exited?.KilledFor is { } name && RunnerKills.Parse(name) is null)
        {
            return new FunctionFailed(new EngineFault($"protocol violation: the functions container sent the unknown kill reason {name}") { OutcomeUnknown = touched }, usage, gate.Logs);
        }

        FunctionFailure failure = (exited?.KilledFor is { } known ? RunnerKills.Parse(known) : null) switch
        {
            RunnerKill.Cpu => new LimitExceeded("cpu", (long)budget.Cpu.TotalMilliseconds, (long)usage.Cpu.TotalMilliseconds),
            RunnerKill.Memory => new LimitExceeded("memory", budget.MemoryBytes, exited?.PeakResidentBytes ?? 0),
            RunnerKill.WallClock => new LimitExceeded("wall_clock", (long)budget.WallClock.TotalMilliseconds, (long)usage.Wall.TotalMilliseconds),
            RunnerKill.Stack => new LimitExceeded("stack", budget.MaxStackBytes, budget.MaxStackBytes),
            RunnerKill.Deferred => new Cancelled(Cancelled.Deferred),
            RunnerKill.IdleCpu => new Cancelled("the runner used CPU while no invocation ran and was stopped; the call can be retried"),
            RunnerKill.Threads => new LimitExceeded("threads", FrameLimits.MaxRunnerThreads, FrameLimits.MaxRunnerThreads + 1),
            null when exited?.Reason == "pressure" => new Cancelled("the server was short of memory for functions and stopped this runner; the call can be retried"),
            null => new EngineFault("the runner stopped: " + Stopped(exited) + (touched ? "; the invocation had called the host or logged, so its outcome is unknown" : ""))
            {
                OutcomeUnknown = touched,
                EscapeAttempt = exited?.ExitCode == FrameLimits.SystemCallSignalExit,
            },
            _ => throw new ArgumentOutOfRangeException(nameof(exited)),
        };
        return new FunctionFailed(failure, usage, gate.Logs);
    }

    public static string Stopped(ExitedMessage? exited) => (exited?.Reason ?? "it was lost") + exited?.ExitCode switch
    {
        null => "",
        FrameLimits.SystemCallSignalExit => " (killed by the system call filter, SIGSYS)",
        > 128 and var code => $" (signal {code - 128})",
        var code => $" (exit code {code})",
    };

    private bool Throttled(RemoteRunner runner) => pool.Health.Shares.Any(share => share.Runner == runner.Id && (share.Frozen || share.ThrottledMilliseconds > 0));

    private static FunctionDiagnostic? Validate(FunctionArtifact artifact)
    {
        var problem = Problem(artifact);
        return problem is null ? null : new FunctionDiagnostic(FunctionDiagnosticSeverity.Error, "invalid_artifact", problem, null);
    }

    private static string? Problem(FunctionArtifact artifact)
    {
        var parts = artifact.Parts;
        if (parts.Count is 0 or > FrameLimits.MaxArtifactParts)
        {
            return $"the artifact must have 1 to {FrameLimits.MaxArtifactParts} parts";
        }

        if (parts.Count(static part => part.Role == FunctionArtifactRole.Module) != 1)
        {
            return "the artifact must have exactly one module";
        }

        if (parts.Count(static part => part.Role == FunctionArtifactRole.LineMap) > 1)
        {
            return "the artifact may have at most one line map";
        }

        if (artifact.Language == FunctionLanguage.JavaScript && parts.Any(static part => part.Role == FunctionArtifactRole.Dependency))
        {
            return "a JavaScript artifact has no dependency parts; bundle them into the module";
        }

        if (parts.Any(static part => part.Name.Length is 0 or > 256 || part.Name.Any(char.IsControl))
            || parts.Select(static part => part.Name).Distinct(StringComparer.Ordinal).Count() != parts.Count)
        {
            return "every part needs a unique name of 1 to 256 printable characters";
        }

        var codeBytes = parts.Where(static part => part.Role != FunctionArtifactRole.LineMap).Sum(static part => (long)part.Bytes.Length);
        if (codeBytes > FrameLimits.MaxCodeBytes(artifact.Language) || parts.Any(static part => part.Bytes.Length == 0))
        {
            return $"the code parts must be non-empty and at most {FrameLimits.MaxCodeBytes(artifact.Language) / (1024 * 1024)} MiB together";
        }

        if (artifact.LineMap is { Bytes.Length: > FrameLimits.MaxLineMapBytes })
        {
            return $"the line map must be at most {FrameLimits.MaxLineMapBytes / (1024 * 1024)} MiB";
        }

        foreach (var part in parts)
        {
            if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(part.Bytes.Span)), part.Sha256, StringComparison.Ordinal))
            {
                return $"the part {part.Name} does not match its SHA-256";
            }
        }

        var dependencies = parts.Where(static part => part.Role == FunctionArtifactRole.Dependency).Select(static part => part.Sha256).ToHashSet(StringComparer.Ordinal);
        if (artifact.VerifiedPackageSha256.FirstOrDefault(sha => !dependencies.Contains(sha)) is { } stray)
        {
            return $"the verified package {stray} is not a dependency part of the artifact";
        }

        return string.Equals(FunctionArtifact.CanonicalSha256(parts), artifact.Sha256, StringComparison.Ordinal)
            ? null
            : "the artifact does not match its SHA-256";
    }

    private static FunctionPrepareOutcome Prepared(FunctionArtifact artifact, Frame frame)
    {
        if (frame.Read<PreparedMessage>() is not FrameHeaderValue<PreparedMessage> prepared)
        {
            return Failed("runner_fault", "the runner sent a malformed prepare result");
        }

        return prepared.Value.Kind switch
        {
            "prepared" => new RemotePreparedFunction(artifact, prepared.Value.Exports ?? [], frame.Payload.ToArray(), prepared.Value.ApproximateBytes),
            "busy" => new FunctionBusy(TimeSpan.FromMilliseconds(prepared.Value.RetryAfterMilliseconds)),
            "buildFailed" when prepared.Value.Diagnostics is { Count: > 0 } diagnostics => new FunctionBuildFailed([.. diagnostics.Select(static diagnostic => diagnostic.FromWire())]),
            "buildFailed" => Failed("build_failed", "the function did not build and the engine gave no reason"),
            "unavailable" => new FunctionPrepareUnavailable(
                prepared.Value.Diagnostics is [var first, ..] ? first.Code : "runner_fault",
                prepared.Value.Diagnostics is [var reason, ..] ? reason.Message : "the runner could not prepare the function",
                TimeSpan.FromMilliseconds(Math.Max(100, prepared.Value.RetryAfterMilliseconds))),
            var unknown => Failed("runner_fault", $"protocol violation: the runner sent the unknown prepare result {unknown}"),
        };
    }

    private static ExchangeFinished Finished(FunctionRunOutcome outcome) => new(outcome);

    private static FunctionBuildFailed Failed(string code, string message) =>
        new([new FunctionDiagnostic(FunctionDiagnosticSeverity.Error, code, message, null)]);

    private static long NewId() => Interlocked.Increment(ref nextId);

    private static long nextId;
}

internal sealed record ExchangeFinished(FunctionRunOutcome Outcome);

internal sealed record ExchangeMissing;

internal sealed record ExchangeNotStarted;

internal readonly union ExchangeResult(ExchangeFinished, ExchangeMissing, ExchangeNotStarted);
