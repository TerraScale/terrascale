using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Sockets;
using TerraScale.Functions.Protocol;
using TerraScale.Functions.Runtime;

namespace TerraScale.Functions.Runner.Launcher;

public sealed partial class LauncherHost : IAsyncDisposable
{
    public const int ProtocolVersion = FrameLimits.ProtocolVersion;

    private readonly ConcurrentDictionary<uint, RunnerProcess> runners = new();
    private readonly CancellationTokenSource stopping = new();
    private readonly SpawnThread spawner;
    private readonly CpuShares shares;
    private FrameChannel? server;
    private string? signalsRefused;
    private uint nextId;
    private long generation;
    private long retiredCpu;
    private long workingMemoryLimit;
    private string? problem;
    private int hadTraffic;
    private int evicting;

    private readonly LauncherOptions options;
    private readonly TimeProvider time;
    private readonly Action<string> log;

    public LauncherHost(LauncherOptions options, TimeProvider time, Action<string> log)
    {
        this.options = options;
        this.time = time;
        this.log = log;
        spawner = new();
        shares = new CpuShares(time, options.ContainerCpuMilli > 0 ? options.ContainerCpuMilli : CpuShares.ContainerCeilingMilli(), SignalRefused);
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stopping.Token);
        var token = linked.Token;
        var watch = Task.Run(() => WatchAsync(token), CancellationToken.None);
        try
        {
            while (!token.IsCancellationRequested)
            {
                await WaitUntilEmptyAsync(token).ConfigureAwait(false);
                var socket = await AcceptOneAsync(token).ConfigureAwait(false);
                if (socket is null)
                {
                    break;
                }

                using var channel = new FrameChannel(new NetworkStream(socket, true));
                if (!await HandshakeAsync(channel, token).ConfigureAwait(false))
                {
                    log("launcher: the server connection did not send a valid hello");
                    continue;
                }

                server = channel;
                var connected = Interlocked.Increment(ref generation);
                Volatile.Write(ref hadTraffic, options.SparesPerLanguage > 0 ? 1 : 0);
                log("launcher: server connected");
                if (options.SparesPerLanguage > 0)
                {
                    Replenish(connected);
                }

                await ServerLoopAsync(channel, connected, token).ConfigureAwait(false);
                server = null;
                _ = Interlocked.Increment(ref generation);
                log("launcher: server disconnected, stopping every runner");
                foreach (var runner in runners.Values)
                {
                    Kill(runner, KillReason.Stopped);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            await stopping.CancelAsync().ConfigureAwait(false);
            foreach (var runner in runners.Values)
            {
                Kill(runner, KillReason.Stopped);
            }

            try
            {
                await watch.WaitAsync(TimeSpan.FromSeconds(1), CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (TimeoutException)
            {
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await stopping.CancelAsync().ConfigureAwait(false);
        foreach (var runner in runners.Values)
        {
            _ = runner.Signal(PosixSpawn.SignalKill);
            runner.Dispose();
        }

        spawner.Dispose();
        stopping.Dispose();
    }

    private async Task<Socket?> AcceptOneAsync(CancellationToken token)
    {
        var directory = Path.GetDirectoryName(options.SocketPath);
        if (!string.IsNullOrEmpty(directory))
        {
            _ = Directory.CreateDirectory(directory);
        }

        if (File.Exists(options.SocketPath))
        {
            File.Delete(options.SocketPath);
        }

        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(options.SocketPath));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(options.SocketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        listener.Listen(1);
        try
        {
            return await listener.AcceptAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        finally
        {
            listener.Close();
            File.Delete(options.SocketPath);
        }
    }

    private async Task<bool> HandshakeAsync(FrameChannel channel, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var read = await channel.ReadAsync(timeout.Token).ConfigureAwait(false);
            if (read is not Frame { Kind: FrameKind.Hello } frame || frame.Read<HelloMessage>() is not FrameHeaderValue<HelloMessage> { Value: { Version: ProtocolVersion, Role: "server" } hello })
            {
                return false;
            }

            if (!await channel.WriteAsync(Frame.Create(FrameKind.Hello, 0, 0, new HelloMessage(ProtocolVersion, "launcher", BuildIdentity.Current, HelloMessage.KernelIsolation, options.RoundTripEngine)), token).ConfigureAwait(false))
            {
                return false;
            }

            if (!string.Equals(hello.Build, BuildIdentity.Current, StringComparison.Ordinal))
            {
                log($"launcher: refused a server of build {hello.Build}; this launcher is build {BuildIdentity.Current}");
                return false;
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private async Task WaitUntilEmptyAsync(CancellationToken token)
    {
        while (!runners.IsEmpty && !token.IsCancellationRequested)
        {
            await Task.Delay(options.SampleInterval, time, token).ConfigureAwait(false);
        }
    }

    private async Task ServerLoopAsync(FrameChannel channel, long connected, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            FrameRead read;
            try
            {
                read = await channel.ReadAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }

            switch (read)
            {
                case Frame frame:
                    await RouteFromServerAsync(frame, connected, token).ConfigureAwait(false);
                    break;
                case FrameClosed:
                    return;
                case FrameViolation violation:
                    log("launcher: server frame violation: " + violation.Reason);
                    return;
            }
        }
    }

    private async Task RouteFromServerAsync(Frame frame, long connected, CancellationToken token)
    {
        switch (frame.Kind)
        {
            case FrameKind.Spawn:
                _ = Task.Run(() => AssignAsync(frame, connected, token), token);
                return;
            case FrameKind.Canary:
                _ = Task.Run(() => CanaryAsync(frame, connected, token), token);
                return;
            case FrameKind.Stop:
                if (runners.TryGetValue(frame.Runner, out var stopped))
                {
                    Kill(stopped, KillReason.Stopped);
                }

                return;
            case FrameKind.Limits when frame.Read<LimitsMessage>() is FrameHeaderValue<LimitsMessage> limits:
                Interlocked.Exchange(ref workingMemoryLimit, Math.Max(0, limits.Value.MemoryLimitBytes));
                foreach (var thawed in shares.Apply(limits.Value, runners.Values))
                {
                    await ReportFrozenAsync(thawed, time.GetTimestamp(), false, token).ConfigureAwait(false);
                }

                return;
            case FrameKind.Load or FrameKind.Prepare or FrameKind.Run or FrameKind.HostReply or FrameKind.Cancel:
                await ForwardAsync(frame, token).ConfigureAwait(false);
                return;
            case FrameKind.Hello or FrameKind.Spawned or FrameKind.Exited or FrameKind.Ready or FrameKind.Prepared or FrameKind.HostCall
                or FrameKind.Log or FrameKind.Done or FrameKind.Measured or FrameKind.CanaryResult or FrameKind.Status or FrameKind.Retiring
                or FrameKind.Limits:
                log($"launcher: the server sent an unexpected {frame.Kind} frame");
                return;
            default:
                log($"launcher: the server sent an unknown frame kind {(ushort)frame.Kind}");
                return;
        }
    }

    private async Task ForwardAsync(Frame frame, CancellationToken token)
    {
        if (!runners.TryGetValue(frame.Runner, out var runner) || runner.State != RunnerState.Assigned || runner.Canary || runner.KilledFor is not null)
        {
            await SendAsync(Frame.Create(FrameKind.Exited, frame.Runner, frame.Id, new ExitedMessage("unknown runner", null, null, 0, 0)), token).ConfigureAwait(false);
            return;
        }

        var now = time.GetTimestamp();
        switch (frame.Kind)
        {
            case FrameKind.Run when frame.Read<RunMessage>() is FrameHeaderValue<RunMessage> run:
                runner.Active = new ActiveWork(frame.Id, FrameKind.Run, TimeSpan.FromMilliseconds(run.Value.Budget.WallClockMilliseconds), TimeSpan.FromMilliseconds(run.Value.Budget.CpuMilliseconds), Cpu(runner), now) { ProcessCpuStart = ProcessClock.ProcessCpuNanoseconds(runner.Pid) };
                break;
            case FrameKind.Prepare when frame.Read<PrepareMessage>() is FrameHeaderValue<PrepareMessage> prepare:
                var compile = TimeSpan.FromMilliseconds(prepare.Value.Budget.PrepareTimeMilliseconds);
                runner.Active = new ActiveWork(frame.Id, FrameKind.Prepare, compile, compile, Cpu(runner), now) { ProcessCpuStart = ProcessClock.ProcessCpuNanoseconds(runner.Pid) };
                break;
            case FrameKind.Cancel when runner.Active is { } active && active.Id == frame.Id:
                active.CancelledAt = now;
                break;
            default:
                break;
        }

        runner.LastActivity = now;
        if (!runner.Post(frame.WithRunner(0)))
        {
            log($"launcher: runner {runner.Id} did not read its last {RunnerProcess.OutboundFrames} frames and is stopped");
            Kill(runner, KillReason.Outbound);
        }
    }

    private async Task AssignAsync(Frame request, long connected, CancellationToken token)
    {
        var language = request.Read<SpawnMessage>() is FrameHeaderValue<SpawnMessage> spawn ? spawn.Value.Language : FunctionLanguage.JavaScript;
        var started = time.GetTimestamp();
        if (Volatile.Read(ref signalsRefused) is { } refusal)
        {
            await SendAsync(Frame.Create(FrameKind.Spawned, 0, request.Id, new SpawnedMessage(false, refusal, 0, true)), token).ConfigureAwait(false);
            return;
        }

        var spare = runners.Values.FirstOrDefault(candidate => candidate.State == RunnerState.Spare && candidate.Language == language && !candidate.Canary);
        Volatile.Write(ref hadTraffic, 1);
        var runner = spare is null ? null : Claim(spare);
        if (runner is null && runners.Count >= options.MaxRunners)
        {
            await EvictIdleAsync(connected, token).ConfigureAwait(false);
        }

        runner ??= await StartAsync(language, false, 0, connected, token).ConfigureAwait(false) is { } fresh ? Claim(fresh) : null;
        var micros = (long)time.GetElapsedTime(started).TotalMicroseconds;
        var answer = runner is null
            ? new SpawnedMessage(false, problem ?? "the functions launcher is full", micros)
            : new SpawnedMessage(true, null, micros);
        runner?.LastActivity = time.GetTimestamp();
        await SendAsync(Frame.Create(FrameKind.Spawned, runner?.Id ?? 0, request.Id, answer), token).ConfigureAwait(false);
        Replenish(connected);
    }

    private async Task EvictIdleAsync(long connected, CancellationToken token)
    {
        if (!Connected(connected))
        {
            return;
        }

        var victim = runners.Values
            .Where(static candidate => !candidate.Canary && candidate.Active is null && candidate.KilledFor is null && candidate.State is RunnerState.Assigned or RunnerState.Spare)
            .OrderBy(static candidate => candidate.State == RunnerState.Spare ? 0 : 1)
            .ThenBy(static candidate => candidate.LastActivity)
            .FirstOrDefault();
        if (victim is null)
        {
            log($"launcher: full ({runners.Count}/{options.MaxRunners}) with no idle runner to evict");
            return;
        }

        Interlocked.Increment(ref evicting);
        try
        {
            Kill(victim, KillReason.Idle);
            var deadline = time.GetTimestamp() + (long)(options.KillGrace.TotalSeconds * time.TimestampFrequency) + (time.TimestampFrequency / 2);
            while (runners.Count >= options.MaxRunners && runners.ContainsKey(victim.Id) && time.GetTimestamp() < deadline && Connected(connected))
            {
                if (PosixSpawn.Reap(victim.Pid) is { } code)
                {
                    await FinishAsync(victim, code, token).ConfigureAwait(false);
                    break;
                }

                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(10), time, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
        finally
        {
            Interlocked.Decrement(ref evicting);
        }
    }

    private static RunnerProcess? Claim(RunnerProcess runner)
    {
        lock (runner)
        {
            if (runner.State is RunnerState.Spare or RunnerState.Starting && !runner.Canary && runner.KilledFor is null)
            {
                runner.State = RunnerState.Assigned;
                return runner;
            }

            return null;
        }
    }

    private void Replenish(long connected)
    {
        if (server is null || options.SparesPerLanguage <= 0 || Volatile.Read(ref hadTraffic) == 0 || Volatile.Read(ref evicting) > 0 || Interlocked.Read(ref generation) != connected || Volatile.Read(ref signalsRefused) is not null)
        {
            return;
        }

        foreach (var language in options.Languages)
        {
            var spares = runners.Values.Count(runner => runner.Language == language && runner.State is RunnerState.Spare or RunnerState.Starting && !runner.Canary);
            for (var missing = options.SparesPerLanguage - spares; missing > 0; missing--)
            {
                _ = Task.Run(async () =>
                {
                    if (await StartAsync(language, false, 0, connected, stopping.Token).ConfigureAwait(false) is { } spare)
                    {
                        lock (spare)
                        {
                            if (spare.State == RunnerState.Starting)
                            {
                                spare.State = RunnerState.Spare;
                            }
                        }
                    }
                });
            }
        }
    }

    private async Task<RunnerProcess?> StartAsync(FunctionLanguage language, bool canary, long canaryRequest, long connected, CancellationToken token)
    {
        if (runners.Count >= options.MaxRunners + (canary ? 1 : 0) || !Connected(connected))
        {
            return null;
        }

        var arguments = new List<string> { canary ? "canary" : "run", "--language", language.ToString().ToLowerInvariant() };
        if (options.RoundTripEngine)
        {
            arguments.Add("--round-trip-engine");
        }

        var environment = new List<string>
        {
            "DOTNET_EnableDiagnostics=0",
            "DOTNET_TieredPGO=0",
            "DOTNET_gcServer=0",
            "DOTNET_gcConcurrent=0",
            "DOTNET_GCgen0size=0x400000",
            "DOTNET_GCHeapHardLimit=0x" + options.RunnerHeapLimitBytes.ToString("X", CultureInfo.InvariantCulture),
        };
        if (options.DotnetRoot is { Length: > 0 } root)
        {
            environment.Add("DOTNET_ROOT=" + root);
        }

        var spawned = await spawner.StartAsync(() => PosixSpawn.Start(options.RunnerPath, arguments, environment, AppContext.BaseDirectory)).ConfigureAwait(false);
        RunnerProcess? started = spawned switch
        {
            SpawnedProcess process => new RunnerProcess(Interlocked.Increment(ref nextId), language, process.Pid, process.Socket, process.ErrorPipe, process.Pidfd, time.GetTimestamp()) { Canary = canary, CanaryRequest = canaryRequest, Generation = connected },
            SpawnFailed => null,
        };
        if (started is not { } runner)
        {
            problem = "launcher: " + (spawned is SpawnFailed failed ? failed.Reason : "the runner could not be started");
            log(problem);
            return null;
        }

        runners[runner.Id] = runner;
        runner.StartErrorReader();
        runner.StartWriter(failed => Kill(failed, KillReason.Stopped));
        _ = Task.Run(() => RunnerLoopAsync(runner, token), token);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(options.StartTimeout);
        ReadyMessage? ready;
        try
        {
            ready = await runner.Ready.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            ready = null;
        }

        if (ready is null || !Connected(connected))
        {
            Kill(runner, KillReason.Stopped);
            return null;
        }

        problem = null;
        return runner;
    }

    private async Task RunnerLoopAsync(RunnerProcess runner, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var read = await runner.Channel.ReadAsync(token).ConfigureAwait(false);
            if (read is not Frame frame)
            {
                break;
            }

            if (!await RouteFromRunnerAsync(runner, frame, token).ConfigureAwait(false))
            {
                break;
            }
        }

        Kill(runner, KillReason.Stopped);
    }

    private async Task<bool> RouteFromRunnerAsync(RunnerProcess runner, Frame frame, CancellationToken token)
    {
        switch (frame.Kind)
        {
            case FrameKind.Ready when runner.State == RunnerState.Starting && frame.Read<ReadyMessage>() is FrameHeaderValue<ReadyMessage> ready:
                if (ready.Value.Problem is { } refused)
                {
                    problem = "sandbox refused: " + refused;
                    log("launcher: " + problem);
                    _ = runner.Ready.TrySetResult(null);
                    return false;
                }

                runner.Thread = ready.Value.InvocationThread;
                _ = runner.Ready.TrySetResult(ready.Value);
                return true;
            case FrameKind.CanaryResult when runner.Canary && frame.Read<CanaryResultMessage>() is FrameHeaderValue<CanaryResultMessage> result:
                _ = Task.Run(async () =>
                {
                    var signals = await SignalProof.RunAsync(runner, stopped => Kill(stopped, KillReason.Stopped), time).ConfigureAwait(false);
                    var merged = new CanaryResultMessage([.. result.Value.Probes, .. signals], result.Value.Passed && signals.All(static probe => probe.Blocked));
                    await SendAsync(Frame.Create(FrameKind.CanaryResult, 0, runner.CanaryRequest, merged), token).ConfigureAwait(false);
                }, token);
                return true;
            case FrameKind.Done or FrameKind.Prepared when runner.State == RunnerState.Assigned && runner.Active is { } active && active.Id == frame.Id:
                var cpu = Math.Max(0, Cpu(runner) - active.CpuStart);
                runner.Active = null;
                runner.IdleCpuMark = -1;
                runner.LastActivity = time.GetTimestamp();
                runner.CpuTotal += cpu;
                if (frame.Kind == FrameKind.Done)
                {
                    runner.Invocations++;
                }

                await SendAsync(Frame.Create(FrameKind.Measured, runner.Id, frame.Id, new MeasuredMessage(cpu, active.PeakResident, null)), token).ConfigureAwait(false);
                await SendAsync(frame.WithRunner(runner.Id), token).ConfigureAwait(false);
                return true;
            case FrameKind.HostCall or FrameKind.Log when runner.State == RunnerState.Assigned && runner.Active is not null:
                await SendAsync(frame.WithRunner(runner.Id), token).ConfigureAwait(false);
                return true;
            case FrameKind.Retiring when frame.Read<RetiringMessage>() is FrameHeaderValue<RetiringMessage> retiring:
                runner.Retiring = true;
                log($"launcher: runner {runner.Id} retires: {retiring.Value.Reason}");
                if (runner.State == RunnerState.Assigned && !runner.Canary)
                {
                    await SendAsync(frame.WithRunner(runner.Id), token).ConfigureAwait(false);
                }

                Kill(runner, KillReason.Retired);
                return false;
            default:
                log($"launcher: runner {runner.Id} sent an unexpected {frame.Kind} frame and is stopped");
                return false;
        }
    }

    private async Task CanaryAsync(Frame request, long connected, CancellationToken token)
    {
        var targets = request.Read<CanaryMessage>() is FrameHeaderValue<CanaryMessage> message ? message.Value : new CanaryMessage([], [], []);
        var sibling = runners.Values.FirstOrDefault(runner => runner.State is RunnerState.Spare or RunnerState.Assigned);
        var pids = new List<int>(targets.ServerPids) { Environment.ProcessId };
        if (sibling is not null)
        {
            pids.Add(sibling.Pid);
        }

        var canary = await StartAsync(options.Languages.Count > 0 ? options.Languages[0] : FunctionLanguage.JavaScript, true, request.Id, connected, token).ConfigureAwait(false);
        if (canary is null)
        {
            await SendAsync(Frame.Create(FrameKind.CanaryResult, 0, request.Id, new CanaryResultMessage([new CanaryProbe("start the canary runner", false, problem ?? "the canary runner did not start")], false)), token).ConfigureAwait(false);
            return;
        }

        canary.State = RunnerState.Assigned;
        canary.Active = new ActiveWork(request.Id, FrameKind.Canary, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), Cpu(canary), time.GetTimestamp());
        var targetsWithSocket = new CanaryMessage(targets.DataFiles, pids, [.. targets.Addresses, "unix:" + options.SocketPath]);
        if (!canary.Post(Frame.Create(FrameKind.Canary, 0, request.Id, targetsWithSocket)))
        {
            Kill(canary, KillReason.Stopped);
        }
    }

    private async Task WatchAsync(CancellationToken token)
    {
        var lastStatus = time.GetTimestamp();
        while (!token.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(options.SampleInterval, time, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            var now = time.GetTimestamp();
            foreach (var runner in runners.Values)
            {
                if (PosixSpawn.Reap(runner.Pid) is { } code)
                {
                    await FinishAsync(runner, code, token).ConfigureAwait(false);
                    continue;
                }

                if (server is null || runner.Generation != Interlocked.Read(ref generation))
                {
                    Kill(runner, KillReason.Stopped);
                    continue;
                }

                Check(runner, now);
            }

            RelieveMemoryPressure();
            shares.Tick(runners.Values, now);

            if (time.GetElapsedTime(lastStatus) >= options.StatusInterval)
            {
                lastStatus = now;
                foreach (var frozen in runners.Values.Where(static runner => runner.Frozen && runner.Active is not null))
                {
                    await ReportFrozenAsync(frozen, now, true, token).ConfigureAwait(false);
                }

                var resident = runners.Values.Sum(runner => Math.Max(0, ProcessClock.ResidentBytes(runner.Pid)));
                var spares = runners.Values.Count(runner => runner.State == RunnerState.Spare);
                var cpu = Interlocked.Read(ref retiredCpu) + runners.Values.Sum(static runner => runner.LastProcessCpu);
                await SendAsync(Frame.Create(FrameKind.Status, 0, 0, new StatusMessage(runners.Count, spares, resident, problem, shares.TotalCpuMilli, shares.PerRunnerCpuMilli, shares.Report(runners.Values, now), shares.CeilingMilli, options.ContainerMemoryLimitBytes, cpu)), token).ConfigureAwait(false);
            }
        }
    }

    private void SignalRefused(RunnerProcess runner, string action, int error)
    {
        if (Interlocked.CompareExchange(ref signalsRefused, $"the launcher could not {action} runner {runner.Id} (errno {error}); it takes no more work until the functions launcher restarts", null) is null)
        {
            problem = signalsRefused;
            log("launcher: " + problem);
        }
    }

    private void Kill(RunnerProcess runner, KillReason reason)
    {
        lock (runner)
        {
            if (runner.State == RunnerState.Gone || runner.KilledFor is not null)
            {
                return;
            }

            runner.KilledFor = reason;
        }

        if (runner.Signal(PosixSpawn.SignalKill) is var error and not 0)
        {
            SignalRefused(runner, "stop", error);
        }
    }

    private async Task FinishAsync(RunnerProcess runner, int exitCode, CancellationToken token)
    {
        RunnerState previous;
        lock (runner)
        {
            previous = runner.State;
            if (previous == RunnerState.Gone)
            {
                return;
            }

            runner.State = RunnerState.Gone;
        }

        _ = runners.TryRemove(runner.Id, out _);
        _ = Interlocked.Add(ref retiredCpu, runner.LastProcessCpu);
        _ = runner.Ready.TrySetResult(null);
        runner.Dispose();
        if (previous == RunnerState.Assigned && !runner.Canary)
        {
            var (reason, killedFor) = Describe(runner.KilledFor);
            if (runner.KilledFor is null && exitCode == 134 && (await runner.ErrorTailAsync(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false)).Contains("Stack overflow", StringComparison.Ordinal))
            {
                killedFor = RunnerKills.Name(RunnerKill.Stack);
            }

            await SendAsync(Frame.Create(FrameKind.Exited, runner.Id, runner.Active?.Id ?? 0, new ExitedMessage(reason, killedFor, exitCode, runner.Active?.LastCpu ?? 0, runner.Active?.PeakResident ?? runner.PeakResident)), token).ConfigureAwait(false);
        }
        else if (runner.Canary && runner.KilledFor is not KillReason.Stopped)
        {
            await SendAsync(Frame.Create(FrameKind.CanaryResult, 0, runner.CanaryRequest, new CanaryResultMessage([new CanaryProbe("canary runner", false, $"the canary runner exited with code {exitCode}")], false)), token).ConfigureAwait(false);
        }

        if (runner.KilledFor == KillReason.Idle && !runners.Values.Any(static other => other.State == RunnerState.Assigned && other.KilledFor is null))
        {
            Volatile.Write(ref hadTraffic, 0);
            return;
        }

        Replenish(runner.Generation);
    }

    private bool Connected(long connected) => server is not null && Interlocked.Read(ref generation) == connected;

    private static long Cpu(RunnerProcess runner) => runner.Thread == 0 ? 0 : Math.Max(0, ProcessClock.ThreadCpuNanoseconds(runner.Pid, runner.Thread));

    private async Task SendAsync(Frame frame, CancellationToken token)
    {
        if (server is { } channel)
        {
            _ = await channel.WriteAsync(frame, token).ConfigureAwait(false);
        }
    }
}
