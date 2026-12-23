using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using TerraScale.Functions.Protocol;
using TerraScale.Functions.Runtime;

namespace TerraScale.Functions.Runner;

internal sealed partial class RunnerLoop(FrameChannel channel, IFunctionEngine engine, TimeProvider time) : IDisposable
{
    private const int MaxModules = 16;
    private const int StackBytes = 16 * 1024 * 1024;
    private static readonly TimeSpan IdleCheck = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan RetireWait = TimeSpan.FromSeconds(5);

    private readonly BlockingCollection<Action> work = new(1);
    private readonly Dictionary<string, FunctionArtifact> artifacts = [];
    private readonly Dictionary<string, PreparedFunction> prepared = [];
    private readonly LinkedList<string> order = new();
    private readonly Lock gate = new();
    private readonly TaskCompletionSource<(int Thread, string? Problem)> threadId = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource retire = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CurrentWork? current;
    private int exitCode;
    private string? retireReason;

    [LibraryImport("libc", EntryPoint = "gettid")]
    private static partial int GetThreadId();

    public void Dispose()
    {
        work.Dispose();
        foreach (var value in prepared.Values)
        {
            value.Dispose();
        }
    }

    public async Task<int> RunAsync(string sandbox)
    {
        var thread = new Thread(Work, StackBytes) { IsBackground = true, Name = "invocation" };
        thread.Start();
        var (tid, steady) = await threadId.Task.ConfigureAwait(false);
        if (!await channel.WriteAsync(Frame.Create(FrameKind.Ready, 0, 0, new ReadyMessage(Environment.ProcessId, tid, sandbox, steady, [engine.Language])), CancellationToken.None).ConfigureAwait(false))
        {
            return 3;
        }

        if (steady is not null)
        {
            return 2;
        }

        using var idle = new PeriodicTimer(IdleCheck, time);
        var ticking = idle.WaitForNextTickAsync().AsTask();
        while (true)
        {
            var reading = channel.ReadAsync(CancellationToken.None).AsTask();
            while (!reading.IsCompleted)
            {
                _ = await Task.WhenAny(reading, retire.Task, ticking).ConfigureAwait(false);
                if (ticking.IsCompleted)
                {
                    ticking = idle.WaitForNextTickAsync().AsTask();
                }

                if (reading.IsCompleted)
                {
                    break;
                }

                if (retire.Task.IsCompleted || (Volatile.Read(ref current) is null && engine.RestartReason is { } reason && Retire(6, reason)))
                {
                    return await RetireAsync(reading).ConfigureAwait(false);
                }
            }

            switch (await reading.ConfigureAwait(false))
            {
                case Frame frame:
                    if (!Dispatch(frame))
                    {
                        return 3;
                    }

                    break;
                case FrameClosed:
                    return Volatile.Read(ref exitCode);
                case FrameViolation:
                    return 3;
            }
        }
    }

    private bool Retire(int code, string reason)
    {
        _ = Interlocked.CompareExchange(ref retireReason, reason, null);
        _ = Interlocked.CompareExchange(ref exitCode, code, 0);
        return true;
    }

    private async Task<int> RetireAsync(Task<FrameRead> reading)
    {
        var reason = Volatile.Read(ref retireReason) ?? "the runner retires";
        if (await channel.WriteAsync(Frame.Create(FrameKind.Retiring, 0, 0, new RetiringMessage(reason)), CancellationToken.None).ConfigureAwait(false))
        {
            using var wait = new CancellationTokenSource(RetireWait, time);
            try
            {
                var next = reading;
                while (await next.WaitAsync(wait.Token).ConfigureAwait(false) is Frame)
                {
                    next = channel.ReadAsync(CancellationToken.None).AsTask();
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        return Volatile.Read(ref exitCode);
    }

    private void Work()
    {
        WarmUp.Run(engine);
        _ = threadId.TrySetResult((GetThreadId(), TerraScale.Sandbox.ProcessSandbox.Steady()));
        foreach (var item in work.GetConsumingEnumerable())
        {
            item();
        }
    }

    private bool Dispatch(Frame frame)
    {
        switch (frame.Kind)
        {
            case FrameKind.Load when frame.Read<LoadMessage>() is FrameHeaderValue<LoadMessage> load:
                return Load(load.Value, frame.Payload);
            case FrameKind.Prepare when frame.Read<PrepareMessage>() is FrameHeaderValue<PrepareMessage> prepare:
                return Schedule(frame.Id, () => Prepare(frame.Id, prepare.Value));
            case FrameKind.Run when frame.Read<RunMessage>() is FrameHeaderValue<RunMessage> run:
                return Schedule(frame.Id, () => Run(frame.Id, run.Value));
            case FrameKind.HostReply when frame.Read<HostReplyMessage>() is FrameHeaderValue<HostReplyMessage> reply:
                current?.Host?.Answer(reply.Value, frame.Payload);
                return true;
            case FrameKind.Cancel:
                if (current is { } active && active.Id == frame.Id)
                {
                    active.Cancel.Cancel();
                    active.Host?.Abandon();
                }

                return true;
            default:
                return false;
        }
    }

    private static HashSet<string> Verified(IReadOnlyList<string>? packages) => new(packages ?? [], StringComparer.Ordinal);

    private bool Load(LoadMessage load, ReadOnlyMemory<byte> payload)
    {
        if (load.Language != engine.Language || load.Parts is not { Count: > 0 and <= FrameLimits.MaxArtifactParts } wires || wires.Any(static wire => wire.Bytes < 0)
            || wires.Sum(static wire => (long)wire.Bytes) != payload.Length)
        {
            return false;
        }

        var parts = new FunctionArtifactPart[wires.Count];
        var offset = 0;
        for (var index = 0; index < wires.Count; index++)
        {
            var wire = wires[index];
            parts[index] = new FunctionArtifactPart(wire.Name, wire.Role, payload.Slice(offset, wire.Bytes).ToArray(), wire.Sha256);
            offset += wire.Bytes;
        }

        var artifact = new FunctionArtifact(load.Language, parts, load.Sha256, []) { VerifiedPackageSha256 = Verified(load.VerifiedPackageSha256) };
        lock (gate)
        {
            artifacts[load.Sha256] = artifact;
            _ = order.Remove(load.Sha256);
            _ = order.AddFirst(load.Sha256);
            while (order.Count > MaxModules)
            {
                var evicted = order.Last!.Value;
                order.RemoveLast();
                _ = artifacts.Remove(evicted);
                if (prepared.Remove(evicted, out var old))
                {
                    old.Dispose();
                }
            }
        }

        return true;
    }

    private bool Schedule(long id, Action action)
    {
        if (Volatile.Read(ref exitCode) != 0)
        {
            return true;
        }

        if (current is not null)
        {
            return false;
        }

        var cancel = new CancellationTokenSource();
        var job = new CurrentWork(id, cancel);
        current = job;
        return work.TryAdd(() =>
        {
            try
            {
                action();
            }
            finally
            {
                _ = Interlocked.CompareExchange(ref current, null, job);
                cancel.Dispose();
                if (Volatile.Read(ref exitCode) != 0)
                {
                    _ = retire.TrySetResult();
                }
            }
        });
    }

    private void Prepare(long id, PrepareMessage message)
    {
        var artifact = Artifact(message.Sha256) is { } held ? held with { VerifiedPackageSha256 = Verified(message.VerifiedPackageSha256) } : null;
        if (artifact is null)
        {
            _ = Finish(Frame.Create(FrameKind.Prepared, 0, id, new PreparedMessage("unavailable", null, [new DiagnosticWire(FunctionDiagnosticSeverity.Error, "module_missing", "the runner does not hold the artifact", null)], 100, 0)));
            return;
        }

        var outcome = Guard(() => engine.PrepareAsync(artifact, message.ProjectId, message.Budget.FromWire(), current!.Cancel.Token).AsTask().GetAwaiter().GetResult());
        switch (outcome)
        {
            case GuardValue<FunctionPrepareOutcome> result:
                _ = Finish(PreparedFrame(id, message.Sha256, result.Value));
                break;
            case EngineFault fault:
                _ = Retire(4, "the engine failed while preparing a function");
                _ = Finish(Frame.Create(FrameKind.Prepared, 0, id, new PreparedMessage("unavailable", null, [new DiagnosticWire(FunctionDiagnosticSeverity.Error, "engine_fault", fault.Message, null)], 1000, 0)));
                break;
            case MemoryExhausted:
                _ = Retire(4, "the engine ran out of memory while preparing a function");
                _ = Finish(Frame.Create(FrameKind.Prepared, 0, id, new PreparedMessage("buildFailed", null, [new DiagnosticWire(FunctionDiagnosticSeverity.Error, "compile_memory", "preparing the function ran out of memory", null)], 0, 0)));
                break;
        }
    }

    private Frame PreparedFrame(long id, string sha, FunctionPrepareOutcome result)
    {
        switch (result)
        {
            case PreparedFunction function:
                lock (gate)
                {
                    if (prepared.Remove(sha, out var old) && !ReferenceEquals(old, function))
                    {
                        old.Dispose();
                    }

                    prepared[sha] = function;
                }

                return Frame.Create(FrameKind.Prepared, 0, id, new PreparedMessage("prepared", function.Exports, null, 0, function.ApproximateBytes), function.ManifestJson);
            case FunctionBuildFailed failed:
                return Frame.Create(FrameKind.Prepared, 0, id, new PreparedMessage("buildFailed", null, [.. failed.Diagnostics.Select(static diagnostic => diagnostic.ToWire())], 0, 0));
            case FunctionBusy busy:
                return Frame.Create(FrameKind.Prepared, 0, id, new PreparedMessage("busy", null, null, (long)busy.RetryAfter.TotalMilliseconds, 0));
            case FunctionPrepareUnavailable unavailable:
                return Frame.Create(FrameKind.Prepared, 0, id, new PreparedMessage("unavailable", null, [new DiagnosticWire(FunctionDiagnosticSeverity.Error, unavailable.Code, unavailable.Reason, null)], (long)unavailable.RetryAfter.TotalMilliseconds, 0));
        }

        return Frame.Create(FrameKind.Prepared, 0, id, new PreparedMessage("buildFailed", null, null, 0, 0));
    }

    private void Run(long id, RunMessage message)
    {
        var budget = message.Budget.FromWire();
        var token = current!.Cancel.Token;
        PreparedFunction? function;
        lock (gate)
        {
            _ = prepared.TryGetValue(message.Sha256, out function);
        }

        if (function is null && Artifact(message.Sha256) is { } artifact)
        {
            var outcome = Guard(() => engine.PrepareAsync(artifact, message.Invocation.ProjectId, budget, token).AsTask().GetAwaiter().GetResult());
            if (outcome is MemoryExhausted)
            {
                _ = Retire(4, "the engine ran out of memory while preparing a function");
                _ = Finish(Frame.Create(FrameKind.Done, 0, id, new DoneMessage(new OutcomeWire("limit", Code: "memory", Limit: budget.MemoryBytes, Observed: GC.GetGCMemoryInfo().HeapSizeBytes))));
                return;
            }

            if (outcome is GuardValue<FunctionPrepareOutcome> result)
            {
                _ = PreparedFrame(id, message.Sha256, result.Value);
                function = result.Value is PreparedFunction ready ? ready : null;
            }
        }

        if (function is null)
        {
            _ = Finish(Frame.Create(FrameKind.Done, 0, id, new DoneMessage(new OutcomeWire("missing"))));
            return;
        }

        switch (message.Invocation.FromWire())
        {
            case FunctionInvocation invocation:
                var host = new ProxyHost(channel, id, time);
                current!.Host = host;
                var ran = Guard(() => engine.RunAsync(function, invocation, host, budget, token).AsTask().GetAwaiter().GetResult());
                switch (ran)
                {
                    case GuardValue<FunctionRunOutcome> outcome:
                        if (outcome.Value is FunctionFailed failed && failed.Failure is Cancelled or LimitExceeded)
                        {
                            _ = Retire(5, "an invocation was stopped while its code ran");
                        }
                        else if (engine.RestartReason is { } restart)
                        {
                            _ = Retire(6, restart);
                        }

                        var (wire, payload) = OutcomeCodec.Encode(outcome.Value);
                        var done = Frame.Create(FrameKind.Done, 0, id, new DoneMessage(wire), payload);
                        if (!Finish(done))
                        {
                            Send(Frame.Create(FrameKind.Done, 0, id, new DoneMessage(new OutcomeWire("limit", Code: "response_size", Limit: budget.MaxResponseBytes, Observed: payload.Length))));
                        }

                        break;
                    case EngineFault fault:
                        _ = Retire(4, "the engine failed while running a function");
                        _ = Finish(Frame.Create(FrameKind.Done, 0, id, new DoneMessage(new OutcomeWire("engineFault", Message: fault.Message))));
                        break;
                    case MemoryExhausted:
                        _ = Retire(4, "the engine ran out of memory while running a function");
                        _ = Finish(Frame.Create(FrameKind.Done, 0, id, new DoneMessage(new OutcomeWire("limit", Code: "memory", Limit: budget.MemoryBytes, Observed: GC.GetGCMemoryInfo().HeapSizeBytes))));
                        break;
                }

                break;
            case Protocol.FrameViolation violation:
                _ = Finish(Frame.Create(FrameKind.Done, 0, id, new DoneMessage(new OutcomeWire("engineFault", Message: violation.Reason))));
                break;
        }
    }

    private static GuardResult<T> Guard<T>(Func<T> action)
    {
        try
        {
            return new GuardValue<T>(action());
        }
        catch (OperationCanceledException)
        {
            return new EngineFault("the engine stopped after cancellation without an outcome");
        }
        catch (InsufficientExecutionStackException error)
        {
            return new EngineFault("the engine ran out of stack: " + error.Message);
        }
        catch (OutOfMemoryException)
        {
            return new MemoryExhausted();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return new EngineFault(error.GetType().Name + ": " + error.Message);
        }
    }

    private FunctionArtifact? Artifact(string sha)
    {
        lock (gate)
        {
            return artifacts.TryGetValue(sha, out var artifact) ? artifact : null;
        }
    }

    private void Send(Frame frame) => _ = channel.Write(frame);

    private bool Finish(Frame frame)
    {
        current = null;
        if (Volatile.Read(ref exitCode) != 0)
        {
            frame = frame.Kind switch
            {
                FrameKind.Done when frame.Read<DoneMessage>() is FrameHeaderValue<DoneMessage> done => Frame.Create(FrameKind.Done, 0, frame.Id, done.Value with { Retiring = true }, frame.Payload),
                FrameKind.Prepared when frame.Read<PreparedMessage>() is FrameHeaderValue<PreparedMessage> ready => Frame.Create(FrameKind.Prepared, 0, frame.Id, ready.Value with { Retiring = true }, frame.Payload),
                _ => frame,
            };
        }

        return channel.Write(frame);
    }

    private sealed class CurrentWork(long id, CancellationTokenSource cancel)
    {
        public long Id { get; } = id;

        public CancellationTokenSource Cancel { get; } = cancel;

        public ProxyHost? Host { get; set; }
    }
}

internal sealed record GuardValue<T>(T Value);

internal sealed record MemoryExhausted;

internal readonly union GuardResult<T>(GuardValue<T>, EngineFault, MemoryExhausted);

