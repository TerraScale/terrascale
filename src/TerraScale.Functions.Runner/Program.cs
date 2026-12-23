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
    case "run" or "canary":
        return await Run(mode == "canary", options).ConfigureAwait(false);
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

static async Task<int> Run(bool canary, IReadOnlyDictionary<string, string> options)
{
    var language = Enum.Parse<FunctionLanguage>(options.GetValueOrDefault("language") ?? "javascript", true);
    using var channel = new FrameChannel(new FileStream(new SafeFileHandle(3, true), FileAccess.ReadWrite, 1, false));
    var engine = EngineCatalog.Create(language, options.ContainsKey("round-trip-engine"));
    var policy = SandboxPolicy.Runtime();
    var state = ProcessSandbox.Apply(policy);
    var sandbox = JsonSerializer.Serialize(state, FunctionsJson.Options);
    if (!state.Complete || engine is null)
    {
        var problem = state.Problem ?? $"no engine for {language} is built into this runner";
        _ = await channel.WriteAsync(Frame.Create(FrameKind.Ready, 0, 0, new ReadyMessage(Environment.ProcessId, 0, sandbox, problem, [])), CancellationToken.None).ConfigureAwait(false);
        return 2;
    }

    using (engine)
    {
        if (canary)
        {
            return await Canary(channel, sandbox).ConfigureAwait(false);
        }

        using var loop = new RunnerLoop(channel, engine, TimeProvider.System);
        return await loop.RunAsync(sandbox).ConfigureAwait(false);
    }
}

static async Task<int> Canary(FrameChannel channel, string sandbox)
{
    _ = await channel.WriteAsync(Frame.Create(FrameKind.Ready, 0, 0, new ReadyMessage(Environment.ProcessId, 0, sandbox, null, [])), CancellationToken.None).ConfigureAwait(false);
    if (await channel.ReadAsync(CancellationToken.None).ConfigureAwait(false) is not Frame { Kind: FrameKind.Canary } frame
        || frame.Read<CanaryMessage>() is not FrameHeaderValue<CanaryMessage> targets)
    {
        return 3;
    }

    var probes = SandboxProbe.Attack(new AttackTargets(targets.Value.DataFiles, targets.Value.ServerPids, targets.Value.Addresses));
    var result = new CanaryResultMessage([.. probes.Select(static probe => new CanaryProbe(probe.Probe, probe.Blocked, probe.Detail))], probes.All(static probe => probe.Passed));
    _ = await channel.WriteAsync(Frame.Create(FrameKind.CanaryResult, 0, frame.Id, result), CancellationToken.None).ConfigureAwait(false);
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

    public static int Number(IReadOnlyDictionary<string, string> options, string name, int fallback) =>
        options.TryGetValue(name, out var text) && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : fallback;
}
