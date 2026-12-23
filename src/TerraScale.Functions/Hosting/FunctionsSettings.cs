namespace TerraScale.Functions.Hosting;

public sealed record FunctionsSettings(
    bool Enabled,
    string SocketPath,
    int SocketOwner,
    bool Production,
    IReadOnlyList<string> CanaryFiles,
    IReadOnlyList<string> CanaryAddresses)
{
    public const string EnabledVariable = "TS_FUNCTIONS";

    public const string SocketVariable = "TS_FUNCTIONS_SOCKET";

    public const string SocketOwnerVariable = "TS_FUNCTIONS_SOCKET_UID";

    public const int DefaultSocketOwner = 1655;

    public const string CanaryAddressesVariable = "TS_FUNCTIONS_CANARY_ADDRESSES";

    public const string DefaultSocketPath = "/run/ts-fn/launcher.sock";

    public TimeSpan CanaryTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan CanaryInterval { get; init; } = TimeSpan.FromHours(6);

    public static FunctionsSettings FromEnvironment(string dataDirectory, IReadOnlyList<int> serverPorts, bool production)
    {
        var enabled = Environment.GetEnvironmentVariable(EnabledVariable)?.Trim().ToLowerInvariant() is "1" or "true" or "on";
        if (!enabled)
        {
            return new FunctionsSettings(false, DefaultSocketPath, DefaultSocketOwner, production, [], []);
        }

        var socket = Environment.GetEnvironmentVariable(SocketVariable)?.Trim() is { Length: > 0 } configured ? configured : DefaultSocketPath;
        var owner = int.TryParse(Environment.GetEnvironmentVariable(SocketOwnerVariable), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var uid) ? uid : DefaultSocketOwner;
        return new FunctionsSettings(enabled, socket, owner, production, CanaryFilesFor(dataDirectory), CanaryAddressesFor(serverPorts));
    }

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

    private static string[] CanaryAddressesFor(IReadOnlyList<int> serverPorts)
    {
        var addresses = serverPorts.Where(static port => port is > 0 and < 65536).Distinct().Select(static port => $"tcp:127.0.0.1:{port}").ToList();
        if (Environment.GetEnvironmentVariable(CanaryAddressesVariable) is { Length: > 0 } extra)
        {
            addresses.AddRange(extra.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        return [.. addresses.Distinct(StringComparer.Ordinal)];
    }
}
