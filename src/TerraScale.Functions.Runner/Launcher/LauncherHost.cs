using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Sockets;
using TerraScale.Functions.Protocol;
using TerraScale.Functions.Runtime;

namespace TerraScale.Functions.Runner.Launcher;

public sealed class LauncherHost : IAsyncDisposable
{
    public const int ProtocolVersion = FrameLimits.ProtocolVersion;

    private readonly ConcurrentDictionary<uint, RunnerProcess> runners = new();
    private readonly CancellationTokenSource stopping = new();
    private readonly SpawnThread spawner;
    private readonly UidPool uids;
    private readonly CpuShares shares;
    private FrameChannel? server;
    private string? signalsRefused;
    private uint nextId;
    private string? problem;

    private readonly LauncherOptions options;
    private readonly TimeProvider time;
    private readonly Action<string> log;

    public LauncherHost(LauncherOptions options, TimeProvider time, Action<string> log)
    {
        this.options = options;
        this.time = time;
        this.log = log;
        spawner = new(() => options.RunnerUidCount > 0 ? TerraScale.Sandbox.RunnerIdentity.ShareWithChildren() : null);
        uids = new UidPool(options.FirstRunnerUid, options.RunnerUidCount);
        shares = new CpuShares(time, options.ContainerCpuMilli > 0 ? options.ContainerCpuMilli : CpuShares.ContainerCeilingMilli(), SignalRefused);
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stopping.Token);
        var token = linked.Token;
        if (await spawner.Prepared.ConfigureAwait(false) is { } refused)
        {
            log("launcher refused: " + refused);
            return;
        }

        var watch = Task.Run(() => WatchAsync(token), token);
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
            log("launcher: server connected");
            Replenish();
            await ServerLoopAsync(channel, token).ConfigureAwait(false);
            server = null;
            log("launcher: server disconnected, stopping every runner");
            foreach (var runner in runners.Values)
            {
                Kill(runner, KillReason.Stopped);
            }
        }

        await watch.ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await stopping.CancelAsync().ConfigureAwait(false);
        foreach (var runner in runners.Values)
        {
            _ = PosixSpawn.KillNow(runner.Pid);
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
            File.SetUnixFileMode(options.SocketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite);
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

            if (!await channel.WriteAsync(Frame.Create(FrameKind.Hello, 0, 0, new HelloMessage(ProtocolVersion, "launcher", BuildIdentity.Current, options.Isolation == LauncherIsolation.Gvisor ? "gvisor" : "runc", options.RoundTripEngine, options.RunnerUidCount > 0)), token).ConfigureAwait(false))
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

    private async Task ServerLoopAsync(FrameChannel channel, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var read = await channel.ReadAsync(token).ConfigureAwait(false);
            switch (read)
            {
                case Frame frame:
                    await RouteFromServerAsync(frame, token).ConfigureAwait(false);
                    break;
                case FrameClosed:
                    return;
                case FrameViolation violation:
                    log("launcher: server frame violation: " + violation.Reason);
                    return;
            }
        }
    }

    private async Task RouteFromServerAsync(Frame frame, CancellationToken token)
    {
        switch (frame.Kind)
        {
            case FrameKind.Spawn:
                _ = Task.Run(() => AssignAsync(frame, token), token);
                return;
            case FrameKind.Canary:
                _ = Task.Run(() => CanaryAsync(frame, token), token);
                return;
            case FrameKind.Stop:
                if (runners.TryGetValue(frame.Runner, out var stopped))
                {
                    Kill(stopped, KillReason.Stopped);
                }

                return;
            case FrameKind.Limits when frame.Read<LimitsMessage>() is FrameHeaderValue<LimitsMessage> limits:
                foreach (var thawed in shares.Apply(limits.Value, runners.Values))
                {
                    await ReportFrozenAsync(thawed, time.GetTimestamp(), false, token).ConfigureAwait(false);
                }

                return;
            case FrameKind.Load or FrameKind.Prepare or FrameKind.Run or FrameKind.HostReply or FrameKind.Cancel:
                await ForwardToRunnerAsync(frame, token).ConfigureAwait(false);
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

    private async Task ForwardToRunnerAsync(Frame frame, CancellationToken token)
    {
        if (!runners.TryGetValue(frame.Runner, out var runner) || runner.State != RunnerState.Assigned || runner.Canary)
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
        if (!await runner.Channel.WriteAsync(frame.WithRunner(0), token).ConfigureAwait(false))
        {
            Kill(runner, KillReason.Stopped);
        }
    }

    private async Task AssignAsync(Frame request, CancellationToken token)
    {
        var language = request.Read<SpawnMessage>() is FrameHeaderValue<SpawnMessage> spawn ? spawn.Value.Language : FunctionLanguage.JavaScript;
        var started = time.GetTimestamp();
        if (Volatile.Read(ref signalsRefused) is { } refusal)
        {
            await SendAsync(Frame.Create(FrameKind.Spawned, 0, request.Id, new SpawnedMessage(false, refusal, 0)), token).ConfigureAwait(false);
            return;
        }

        var spare = runners.Values.FirstOrDefault(candidate => candidate.State == RunnerState.Spare && candidate.Language == language && !candidate.Canary);
        var runner = spare is null ? null : Claim(spare);
        runner ??= await StartAsync(language, false, 0, token).ConfigureAwait(false) is { } fresh ? Claim(fresh) : null;
        var micros = (long)time.GetElapsedTime(started).TotalMicroseconds;
        var answer = runner is null
            ? new SpawnedMessage(false, problem ?? "the functions container is full", micros)
            : new SpawnedMessage(true, null, micros);
        runner?.LastActivity = time.GetTimestamp();
        await SendAsync(Frame.Create(FrameKind.Spawned, runner?.Id ?? 0, request.Id, answer), token).ConfigureAwait(false);
        Replenish();
    }

    private static RunnerProcess? Claim(RunnerProcess runner)
    {
        lock (runner)
        {
            if (runner.State is RunnerState.Spare or RunnerState.Starting && !runner.Canary)
            {
                runner.State = RunnerState.Assigned;
                return runner;
            }

            return null;
        }
    }

    private void Replenish()
    {
        if (server is null || Volatile.Read(ref signalsRefused) is not null)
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
                    if (await StartAsync(language, false, 0, stopping.Token).ConfigureAwait(false) is { } spare)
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

    private async Task<RunnerProcess?> StartAsync(FunctionLanguage language, bool canary, long canaryRequest, CancellationToken token)
    {
        if (runners.Count >= options.MaxRunners + (canary ? 1 : 0))
        {
            return null;
        }

        var arguments = new List<string> { canary ? "canary" : "run", "--language", language.ToString().ToLowerInvariant(), "--isolation", options.Isolation == LauncherIsolation.Gvisor ? "gvisor" : "runc" };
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

        var uid = 0;
        if (options.RunnerUidCount > 0)
        {
            uid = uids.Take();
            if (uid == 0)
            {
                problem = "launcher: every runner uid is in use";
                log(problem);
                return null;
            }

            arguments.AddRange(["--uid", uid.ToString(CultureInfo.InvariantCulture), "--gid", uid.ToString(CultureInfo.InvariantCulture)]);
        }

        var spawned = await spawner.StartAsync(() => PosixSpawn.Start(options.RunnerPath, arguments, environment, AppContext.BaseDirectory)).ConfigureAwait(false);
        RunnerProcess? started = spawned switch
        {
            SpawnedProcess process => new RunnerProcess(Interlocked.Increment(ref nextId), language, process.Pid, process.Socket, process.ErrorPipe, time.GetTimestamp()) { Canary = canary, CanaryRequest = canaryRequest, Uid = uid },
            SpawnFailed => null,
        };
        if (started is not { } runner)
        {
            uids.Release(uid);
            problem = "launcher: " + (spawned is SpawnFailed failed ? failed.Reason : "the runner could not be started");
            log(problem);
            return null;
        }

        runners[runner.Id] = runner;
        runner.StartErrorReader();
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

        if (ready is null)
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

                if (runner.Uid > 0 && TerraScale.Sandbox.RunnerIdentity.OwnerOf(runner.Pid) != runner.Uid)
                {
                    problem = $"sandbox refused: runner {runner.Pid} does not run as its own uid {runner.Uid}";
                    log("launcher: " + problem);
                    _ = runner.Ready.TrySetResult(null);
                    return false;
                }

                runner.Thread = ready.Value.InvocationThread;
                _ = runner.Ready.TrySetResult(ready.Value);
                return true;
            case FrameKind.CanaryResult when runner.Canary:
                await SendAsync(frame with { Runner = 0, Id = runner.CanaryRequest }, token).ConfigureAwait(false);
                return false;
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

    private async Task CanaryAsync(Frame request, CancellationToken token)
    {
        var targets = request.Read<CanaryMessage>() is FrameHeaderValue<CanaryMessage> message ? message.Value : new CanaryMessage([], [], []);
        var sibling = runners.Values.FirstOrDefault(runner => runner.State is RunnerState.Spare or RunnerState.Assigned);
        var pids = new List<int>(targets.ServerPids) { Environment.ProcessId };
        if (sibling is not null)
        {
            pids.Add(sibling.Pid);
        }

        var canary = await StartAsync(options.Languages.Count > 0 ? options.Languages[0] : FunctionLanguage.JavaScript, true, request.Id, token).ConfigureAwait(false);
        if (canary is null)
        {
            await SendAsync(Frame.Create(FrameKind.CanaryResult, 0, request.Id, new CanaryResultMessage([new CanaryProbe("start the canary runner", false, problem ?? "the canary runner did not start")], false)), token).ConfigureAwait(false);
            return;
        }

        canary.State = RunnerState.Assigned;
        canary.Active = new ActiveWork(request.Id, FrameKind.Canary, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), Cpu(canary), time.GetTimestamp());
        var targetsWithSocket = new CanaryMessage(targets.DataFiles, pids, [.. targets.Addresses, "unix:" + options.SocketPath]);
        if (!await canary.Channel.WriteAsync(Frame.Create(FrameKind.Canary, 0, request.Id, targetsWithSocket), token).ConfigureAwait(false))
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
                await SendAsync(Frame.Create(FrameKind.Status, 0, 0, new StatusMessage(runners.Count, spares, resident, problem, shares.TotalCpuMilli, shares.PerRunnerCpuMilli, shares.Report(runners.Values, now))), token).ConfigureAwait(false);
            }
        }
    }

    private void RelieveMemoryPressure()
    {
        if (options.ContainerMemoryLimitBytes <= 0)
        {
            return;
        }

        var living = runners.Values.Where(static runner => runner.State != RunnerState.Gone && runner.KilledFor is null).ToList();
        var total = living.Sum(static runner => runner.Resident);
        if (total <= (long)(options.ContainerMemoryLimitBytes * options.MemoryPressureShare))
        {
            return;
        }

        var victim = living.Where(static runner => runner.Active is null && runner.State != RunnerState.Starting).MaxBy(static runner => runner.Resident)
            ?? living.MaxBy(static runner => runner.Resident);
        if (victim is not null)
        {
            log($"launcher: runners use {total >> 20} MiB of the {options.ContainerMemoryLimitBytes >> 20} MiB container limit; stopping runner {victim.Id} ({victim.Resident >> 20} MiB)");
            Kill(victim, KillReason.Pressure);
        }
    }

    private void Check(RunnerProcess runner, long now)
    {
        if (runner.State == RunnerState.Gone)
        {
            return;
        }

        if (runner.State == RunnerState.Starting && time.GetElapsedTime(runner.StartedAt, now) > options.StartTimeout + options.KillGrace)
        {
            Kill(runner, KillReason.Stopped);
            return;
        }

        var resident = ProcessClock.ResidentBytes(runner.Pid);
        runner.Resident = Math.Max(0, resident);
        runner.PeakResident = Math.Max(runner.PeakResident, resident);
        if (resident > options.RunnerResidentLimitBytes)
        {
            Kill(runner, KillReason.Memory);
            return;
        }

        if (runner.Active is { } active)
        {
            active.PeakResident = Math.Max(active.PeakResident, resident);
            var frozen = shares.FrozenFor(runner, active, now);
            if (frozen > CpuShares.MaxFrozen)
            {
                Kill(runner, KillReason.Deferred);
                return;
            }

            var wall = time.GetElapsedTime(active.StartedAt, now) - frozen;
            active.LastCpu = Math.Max(active.LastCpu, Math.Max(0, Cpu(runner) - active.CpuStart));
            var cpu = TimeSpan.FromTicks(active.LastCpu / 100);
            var processCpu = active.ProcessCpuStart < 0 ? TimeSpan.Zero : TimeSpan.FromTicks(Math.Max(0, ProcessClock.ProcessCpuNanoseconds(runner.Pid) - active.ProcessCpuStart) / 100);
            var cpuLimit = (active.Cpu * 1.5) + options.KillGrace;
            if (wall > active.Wall + options.KillGrace)
            {
                Kill(runner, KillReason.WallClock);
            }
            else if (cpu > cpuLimit || processCpu > cpuLimit + options.BackgroundCpuAllowance)
            {
                Kill(runner, KillReason.Cpu);
            }
            else if (active.CancelledAt is { } cancelled && time.GetElapsedTime(cancelled, now) > options.CancelGrace)
            {
                Kill(runner, KillReason.Stopped);
            }

            return;
        }

        if (runner.State is RunnerState.Assigned or RunnerState.Spare && IdleCpuExceeded(runner, now))
        {
            Kill(runner, KillReason.IdleCpu);
            return;
        }

        if (runner.State != RunnerState.Assigned)
        {
            return;
        }

        var idle = time.GetElapsedTime(runner.LastActivity, now);
        var age = time.GetElapsedTime(runner.StartedAt, now);
        if (idle > options.IdleTimeout)
        {
            Kill(runner, KillReason.Idle);
        }
        else if (runner.Invocations >= options.MaxInvocations || age > options.MaxLifetime)
        {
            Kill(runner, KillReason.Recycled);
        }
    }

    private bool IdleCpuExceeded(RunnerProcess runner, long now)
    {
        var cpu = ProcessClock.ProcessCpuNanoseconds(runner.Pid);
        if (cpu < 0)
        {
            return false;
        }

        if (runner.IdleCpuMark < 0 || time.GetElapsedTime(runner.IdleWindowStart, now) > options.IdleCpuWindow)
        {
            runner.IdleCpuMark = cpu;
            runner.IdleWindowStart = now;
            return false;
        }

        return TimeSpan.FromTicks((cpu - runner.IdleCpuMark) / 100) > options.IdleCpuAllowance;
    }

    private static (string Reason, string? KilledFor) Describe(KillReason? reason) => reason switch
    {
        null => ("exited", null),
        KillReason.Stopped => ("killed", null),
        KillReason.Memory => ("killed", RunnerKills.Name(RunnerKill.Memory)),
        KillReason.WallClock => ("killed", RunnerKills.Name(RunnerKill.WallClock)),
        KillReason.Cpu => ("killed", RunnerKills.Name(RunnerKill.Cpu)),
        KillReason.Idle => ("idle", null),
        KillReason.Recycled => ("recycled", null),
        KillReason.Pressure => ("pressure", null),
        KillReason.IdleCpu => ("killed", RunnerKills.Name(RunnerKill.IdleCpu)),
        KillReason.Deferred => ("deferred", RunnerKills.Name(RunnerKill.Deferred)),
        KillReason.Retired => ("retired", null),
        _ => throw new ArgumentOutOfRangeException(nameof(reason)),
    };

    private void SignalRefused(RunnerProcess runner, string action, int error)
    {
        if (Interlocked.CompareExchange(ref signalsRefused, $"the launcher could not {action} runner {runner.Id} (errno {error}); it takes no more work until the functions container restarts", null) is null)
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

        if (PosixSpawn.KillNow(runner.Pid) is var error and not 0)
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
        _ = runner.Ready.TrySetResult(null);
        runner.Dispose();
        uids.Release(runner.Uid);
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

        Replenish();
    }

    private async Task ReportFrozenAsync(RunnerProcess runner, long now, bool ahead, CancellationToken token)
    {
        if (runner.Active is not { } active || runner.State != RunnerState.Assigned)
        {
            return;
        }

        var frozen = (long)shares.FrozenFor(runner, active, now).TotalMilliseconds;
        var reported = Math.Min((long)CpuShares.MaxFrozen.TotalMilliseconds, ahead ? frozen + (long)(options.StatusInterval.TotalMilliseconds * 2) : frozen);
        if (reported <= active.FrozenReportedMilliseconds)
        {
            return;
        }

        active.FrozenReportedMilliseconds = reported;
        await SendAsync(Frame.Create(FrameKind.Measured, runner.Id, active.Id, new MeasuredMessage(active.LastCpu, active.PeakResident, null, reported)), token).ConfigureAwait(false);
    }

    private static long Cpu(RunnerProcess runner) => runner.Thread == 0 ? 0 : Math.Max(0, ProcessClock.ThreadCpuNanoseconds(runner.Pid, runner.Thread));

    private async Task SendAsync(Frame frame, CancellationToken token)
    {
        if (server is { } channel)
        {
            _ = await channel.WriteAsync(frame, token).ConfigureAwait(false);
        }
    }
}
