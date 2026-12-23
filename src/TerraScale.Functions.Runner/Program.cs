using System.Globalization;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using TerraScale.Functions.Protocol;
using TerraScale.Functions.Runner;
using TerraScale.Functions.Runner.Launcher;
using TerraScale.Functions.Runtime;
using TerraScale.Sandbox;

var mode = args.Length > 0 ? args[0] : "";
var options = Arguments.Parse(args.Skip(1));
switch (mode)
{
    case "launch":
        return await Launch(options).ConfigureAwait(false);
    case "version":
        Console.WriteLine(BuildIdentity.Current);
        return 0;
    case "run" or "canary":
        return await Run(mode == "canary", options, args).ConfigureAwait(false);
    default:
        await Console.Error.WriteLineAsync("usage: ts-fn-runner launch --socket <path> [--languages javascript,csharp] | run --language <name> | canary --language <name>").ConfigureAwait(false);
        return 2;
}

static async Task<int> Launch(IReadOnlyDictionary<string, string> options)
{
    if (LauncherHardening.Apply() is { } problem)
    {
        await Console.Error.WriteLineAsync("launcher refused: " + problem).ConfigureAwait(false);
        return 2;
    }

    LauncherIsolation? isolation = options.GetValueOrDefault("isolation") switch
    {
        "gvisor" => LauncherIsolation.Gvisor,
        "runc" => LauncherIsolation.Runc,
        _ => null,
    };
    if (isolation is not { } chosen)
    {
        await Console.Error.WriteLineAsync("launcher refused: --isolation must be gvisor or runc").ConfigureAwait(false);
        return 2;
    }

    var uids = options.ContainsKey("runner-uids") ? Arguments.Range(options, "runner-uids") : chosen == LauncherIsolation.Gvisor ? (First: UidPool.DefaultFirst, Count: UidPool.DefaultCount) : (First: 0, Count: 0);
    if (chosen == LauncherIsolation.Gvisor && (uids.Count == 0 || !RunnerIdentity.CanAssign()))
    {
        await Console.Error.WriteLineAsync("launcher refused: gvisor isolation needs a runner uid range and CAP_SETUID, CAP_SETGID and CAP_KILL, because Landlock does not exist there and the launcher must stop runners that run under other uids").ConfigureAwait(false);
        return 2;
    }

    var containerMemory = Arguments.Number(options, "container-memory-mib", 0) * 1024L * 1024;
    if (chosen == LauncherIsolation.Gvisor && containerMemory <= 0)
    {
        await Console.Error.WriteLineAsync("launcher refused: gvisor isolation needs --container-memory-mib, because the sandbox is killed whole at its memory limit").ConfigureAwait(false);
        return 2;
    }

    if (options.ContainsKey("round-trip-engine") && !options.ContainsKey("test-container"))
    {
        await Console.Error.WriteLineAsync("launcher refused: --round-trip-engine runs only with --test-container").ConfigureAwait(false);
        return 2;
    }

    var languages = (options.GetValueOrDefault("languages") ?? "javascript")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(static name => Enum.Parse<FunctionLanguage>(name, true))
        .ToList();
    var launcher = new LauncherOptions(
        options.GetValueOrDefault("socket") ?? "/run/ts-fn/launcher.sock",
        Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "ts-fn-runner"),
        AppContext.BaseDirectory,
        languages)
    {
        SparesPerLanguage = Arguments.Number(options, "spares", 1),
        MaxRunners = Arguments.Number(options, "max-runners", 24),
        RunnerResidentLimitBytes = Arguments.Number(options, "runner-memory-mib", 160) * 1024L * 1024,
        RunnerHeapLimitBytes = Arguments.Number(options, "runner-heap-mib", 96) * 1024L * 1024,
        IdleTimeout = TimeSpan.FromSeconds(Arguments.Number(options, "idle-seconds", 60)),
        DotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT"),
        RoundTripEngine = options.ContainsKey("round-trip-engine"),
        Isolation = chosen,
        FirstRunnerUid = uids.First,
        RunnerUidCount = uids.Count,
        ContainerMemoryLimitBytes = containerMemory,
        ContainerCpuMilli = Arguments.Number(options, "container-cpu-milli", 0),
    };
    using var stop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        stop.Cancel();
    };
    AppDomain.CurrentDomain.ProcessExit += (_, _) => stop.Cancel();
    await using var host = new LauncherHost(launcher, TimeProvider.System, static line => Console.Error.WriteLine(line));
    await host.RunAsync(stop.Token).ConfigureAwait(false);
    return 0;
}

static async Task<int> Run(bool canary, IReadOnlyDictionary<string, string> options, string[] raw)
{
    var language = Enum.Parse<FunctionLanguage>(options.GetValueOrDefault("language") ?? "javascript", true);
    if (Arguments.Number(options, "uid", 0) is var uid and > 0)
    {
        var gid = Arguments.Number(options, "gid", 0);
        var next = new List<string>();
        for (var index = 0; index < raw.Length; index++)
        {
            if (raw[index] is "--uid" or "--gid")
            {
                index++;
                continue;
            }

            next.Add(raw[index]);
        }

        next.AddRange(["--expect-uid", uid.ToString(CultureInfo.InvariantCulture), "--expect-gid", gid.ToString(CultureInfo.InvariantCulture)]);
        var environment = Environment.GetEnvironmentVariables().Keys.OfType<string>().Select(static key => key + "=" + Environment.GetEnvironmentVariable(key)).ToArray();
        var failure = RunnerIdentity.Limit(true) ?? RunnerIdentity.Assume(uid, gid) ?? RunnerIdentity.Execute(Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "ts-fn-runner"), next, environment);
        using var refused = new FrameChannel(new FileStream(new SafeFileHandle(3, true), FileAccess.ReadWrite, 1, false));
        _ = await refused.WriteAsync(Frame.Create(FrameKind.Ready, 0, 0, new ReadyMessage(Environment.ProcessId, 0, "{}", failure, [])), CancellationToken.None).ConfigureAwait(false);
        return 2;
    }

    using var channel = new FrameChannel(new FileStream(new SafeFileHandle(3, true), FileAccess.ReadWrite, 1, false));
    var engine = EngineCatalog.Create(language, options.ContainsKey("round-trip-engine"));
    var underGvisor = options.GetValueOrDefault("isolation") == "gvisor";
    var identity = Arguments.Number(options, "expect-uid", 0) is var expected and > 0
        ? RunnerIdentity.Verify(expected, Arguments.Number(options, "expect-gid", 0))
        : underGvisor ? "identity: under gVisor every runner needs its own uid" : RunnerIdentity.Limit(false);
    var policy = underGvisor ? SandboxPolicy.RuntimeUnderGvisor() : SandboxPolicy.Runtime();
    var state = ProcessSandbox.Apply(policy);
    var sandbox = JsonSerializer.Serialize(state, FunctionsJson.Options);
    if (identity is not null || !state.Complete || engine is null)
    {
        var problem = identity ?? state.Problem ?? $"no engine for {language} is built into this runner";
        _ = await channel.WriteAsync(Frame.Create(FrameKind.Ready, 0, 0, new ReadyMessage(Environment.ProcessId, 0, sandbox, problem, [])), CancellationToken.None).ConfigureAwait(false);
        return 2;
    }

    using (engine)
    {
        if (canary)
        {
            return await Canary(channel, sandbox, underGvisor).ConfigureAwait(false);
        }

        using var loop = new RunnerLoop(channel, engine, TimeProvider.System);
        return await loop.RunAsync(sandbox).ConfigureAwait(false);
    }
}

static async Task<int> Canary(FrameChannel channel, string sandbox, bool underGvisor)
{
    _ = await channel.WriteAsync(Frame.Create(FrameKind.Ready, 0, 0, new ReadyMessage(Environment.ProcessId, 0, sandbox, null, [])), CancellationToken.None).ConfigureAwait(false);
    if (await channel.ReadAsync(CancellationToken.None).ConfigureAwait(false) is not Frame { Kind: FrameKind.Canary } frame
        || frame.Read<CanaryMessage>() is not FrameHeaderValue<CanaryMessage> targets)
    {
        return 3;
    }

    if (ProcessSandbox.Steady() is { } steady)
    {
        var refused = new CanaryResultMessage([new CanaryProbe("install the steady system call filter", false, steady)], false);
        _ = await channel.WriteAsync(Frame.Create(FrameKind.CanaryResult, 0, frame.Id, refused), CancellationToken.None).ConfigureAwait(false);
        return 0;
    }

    var probes = SandboxProbe.Attack(new AttackTargets(targets.Value.DataFiles, targets.Value.ServerPids, targets.Value.Addresses), underGvisor);
    var result = new CanaryResultMessage([.. probes.Select(static probe => new CanaryProbe(probe.Probe, probe.Blocked, probe.Detail))], probes.All(static probe => probe.Passed));
    _ = await channel.WriteAsync(Frame.Create(FrameKind.CanaryResult, 0, frame.Id, result), CancellationToken.None).ConfigureAwait(false);
    using var spinning = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var spinner = new Thread(() =>
    {
        while (!spinning.IsCancellationRequested)
        {
            Thread.SpinWait(1000);
        }
    }) { IsBackground = true };
    spinner.Start();
    try
    {
        _ = await channel.ReadAsync(spinning.Token).ConfigureAwait(false);
    }
    catch (OperationCanceledException)
    {
    }

    return 0;
}

internal static class Arguments
{
    public static Dictionary<string, string> Parse(IEnumerable<string> values)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        string? key = null;
        foreach (var value in values)
        {
            if (value.StartsWith("--", StringComparison.Ordinal))
            {
                key = value[2..];
                result[key] = "";
            }
            else if (key is not null)
            {
                result[key] = value;
                key = null;
            }
        }

        return result;
    }

    public static (int First, int Count) Range(IReadOnlyDictionary<string, string> options, string name)
    {
        if (!options.TryGetValue(name, out var text) || text.Split('-') is not [var first, var last]
            || !int.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out var start)
            || !int.TryParse(last, NumberStyles.None, CultureInfo.InvariantCulture, out var end)
            || start <= 0 || end < start || end - start >= UidPool.DefaultCount)
        {
            return (0, 0);
        }

        return (start, end - start + 1);
    }

    public static int Number(IReadOnlyDictionary<string, string> options, string name, int fallback) =>
        options.TryGetValue(name, out var text) && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : fallback;
}
