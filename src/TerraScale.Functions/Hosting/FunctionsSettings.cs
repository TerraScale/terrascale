namespace TerraScale.Functions.Hosting;

public sealed record FunctionsSettings(
    bool Enabled,
    SocketFolderOutcome Socket,
    string RunnerPath,
    bool Production,
    bool TestEngine,
    IReadOnlyList<string> CanaryFiles,
    IReadOnlyList<string> CanaryAddresses)
{
    public const string EnabledVariable = "TS_FUNCTIONS";

    public const string RunnerVariable = "TS_FUNCTIONS_RUNNER";

    public const string TestEngineVariable = "TS_FUNCTIONS_TEST_ENGINE";

    public const string CanaryAddressesVariable = "TS_FUNCTIONS_CANARY_ADDRESSES";

    public const string WarmStartVariable = "TS_FUNCTIONS_WARM_START";

    public static string DefaultRunnerPath => Path.Combine(AppContext.BaseDirectory, "fn", "ts-fn-runner");

    public TimeSpan CanaryTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan CanaryInterval { get; init; } = TimeSpan.FromHours(6);

    public bool LazyStart { get; init; } = true;

    public long ContainerMemoryBytes { get; init; }

    public long FunctionsMemoryBytes { get; init; }

    public long LauncherMemoryBytes { get; init; }

    public long ContainerCpuMilli { get; init; }

    public int MaxRunners { get; init; } = 5;

    public int SparesPerLanguage { get; init; } = 1;

    public static FunctionsSettings FromEnvironment(string dataDirectory, IReadOnlyList<int> serverPorts, IReadOnlyList<string?> serverSockets, bool production)
    {
        if (!On(EnabledVariable))
        {
            return new FunctionsSettings(false, new SocketFolderRefused("functions are off"), DefaultRunnerPath, production, false, [], []);
        }

        var runner = Environment.GetEnvironmentVariable(RunnerVariable)?.Trim() is { Length: > 0 } configured ? Path.GetFullPath(configured) : DefaultRunnerPath;
        var containerMemory = ContainerResources.MemoryLimitBytes();
        var functionsMemory = ContainerResources.FunctionsMemoryBytes(containerMemory);
        var warmStart = On(WarmStartVariable);
        return new FunctionsSettings(true, SocketFolder.Prepare(dataDirectory), runner, production, !production && On(TestEngineVariable), CanaryFilesFor(dataDirectory), CanaryAddressesFor(serverPorts, serverSockets))
        {
            LazyStart = !warmStart,
            ContainerMemoryBytes = containerMemory,
            FunctionsMemoryBytes = functionsMemory,
            LauncherMemoryBytes = ContainerResources.LauncherMemoryBytes(functionsMemory),
            ContainerCpuMilli = ContainerResources.CpuCeilingMilli(),
            MaxRunners = ContainerResources.MaxRunnersFor(functionsMemory),
            SparesPerLanguage = 1,
        };
    }

    private static bool On(string variable) =>
        Environment.GetEnvironmentVariable(variable)?.Trim().ToLowerInvariant() is "1" or "true" or "on";

    private static string[] CanaryFilesFor(string dataDirectory)
    {
        var files = new List<string> { Path.GetFullPath(dataDirectory) };
        try
        {
            files.AddRange(Directory.EnumerateFiles(dataDirectory, "*", SearchOption.TopDirectoryOnly).Take(4).Select(Path.GetFullPath));
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        foreach (var entry in Environment.GetEnvironmentVariables().Keys.OfType<string>())
        {
            if (entry.StartsWith("TS_", StringComparison.Ordinal)
                && entry.EndsWith("_FILE", StringComparison.Ordinal)
                && Environment.GetEnvironmentVariable(entry) is { Length: > 0 } path
                && Path.IsPathFullyQualified(path))
            {
                files.Add(path);
            }
        }

        return [.. files.Distinct(StringComparer.Ordinal)];
    }

    private static string[] CanaryAddressesFor(IReadOnlyList<int> serverPorts, IReadOnlyList<string?> serverSockets)
    {
        var addresses = serverPorts.Where(static port => port is > 0 and < 65536).Distinct().Select(static port => $"tcp:127.0.0.1:{port}").ToList();
        addresses.AddRange(serverSockets.OfType<string>().Where(static socket => socket.Length > 0).Select(static socket => "unix:" + Path.GetFullPath(socket)));
        if (Environment.GetEnvironmentVariable(CanaryAddressesVariable) is { Length: > 0 } extra)
        {
            addresses.AddRange(extra.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        return [.. addresses.Distinct(StringComparer.Ordinal)];
    }
}
