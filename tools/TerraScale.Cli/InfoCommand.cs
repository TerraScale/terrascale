using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using TerraScale.Cli.Auth;
using TerraScale.Cli.Toolchains;

namespace TerraScale.Cli;

internal static class CliInfo
{
    internal static string Version { get; } =
        typeof(CliInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(CliInfo).Assembly.GetName().Version?.ToString() ?? "0.0.0";
}

internal static class InfoCommand
{
    private sealed record AppInfo(string Folder, string Language, string Component);
    private sealed record RemoteInfo(bool Configured, string? Url, string? ProjectId, bool ApiKeySet, bool OwnerTokenSet,
        string? Email = null, string? ProjectName = null, string? Message = null);

    private sealed record Info(string Version, string Runtime, string Platform, AppInfo? App, RemoteInfo Remote);

    private static int WriteHelp(bool json) => Program.Print("""
            ts info [folder] [--json]

            Show the ts version, runtime, detected app language, signed-in address and linked project.
            """, json);

    internal static async Task<int> RunAsync(string[] args, CancellationToken ct)
    {
        if (args is [_, "help"] || args.Skip(1).Any(static arg => arg is "--help" or "-h"))
        {
            return WriteHelp(args.Contains("--json", StringComparer.Ordinal));
        }

        var json = args.Contains("--json", StringComparer.Ordinal);
        var targets = args.Skip(1).Where(static arg => arg != "--json").ToArray();
        if (targets.Length > 1 || targets.Any(static arg => arg.StartsWith('-')))
        {
            return Program.Error("Run ts info [folder] [--json].", json);
        }

        var directory = Path.GetFullPath(targets.FirstOrDefault() ?? ".");
        if (targets.Length == 1 && !Directory.Exists(directory))
        {
            return Program.Error($"Folder not found: '{directory}'.", json);
        }

        var info = new Info(
            CliInfo.Version,
            RuntimeInformation.FrameworkDescription,
            RuntimeInformation.RuntimeIdentifier,
            await AppAsync(directory, ct),
            await RemoteAsync(directory, json, ct));

        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(info, Program.CompactJson));
            return 0;
        }

        Console.WriteLine($"ts {info.Version}");
        Console.WriteLine($"Runtime  {info.Runtime} ({info.Platform})");
        Console.WriteLine(info.App is { } app ? $"App  {app.Language}  {app.Folder}" : "App  none detected");

        var remote = info.Remote;
        if (remote.Configured)
        {
            var identity = remote.Email ?? (remote.ApiKeySet ? "API key" : remote.OwnerTokenSet ? "owner token" : "signed in");
            var project = string.IsNullOrEmpty(remote.ProjectName) ? remote.ProjectId : $"{remote.ProjectName} ({remote.ProjectId})";
            Console.WriteLine($"Remote  {remote.Url}  project {project}  {identity}");
        }
        else
        {
            Console.WriteLine($"Remote  {remote.Message}");
        }
        return 0;
    }

    private static async Task<AppInfo?> AppAsync(string directory, CancellationToken ct) =>
        await AppDetector.DetectAsync(directory, ct) switch
        {
            DetectedApp app => new AppInfo(app.Directory, app.Language, app.ComponentPath),
            AmbiguousApp => null,
            UnknownApp => null,
        };

    private static async Task<RemoteInfo> RemoteAsync(string directory, bool json, CancellationToken ct)
    {
        var key = CliConnections.EnvironmentConnection();
        var owner = CliConnections.EnvironmentConnection(owner: true);
        var result = key ?? owner ?? await CliConnections.ResolveAsync(directory, Program.Interactive(json), ct);
        return result switch
        {
            CliAuthFailure failure => new RemoteInfo(false, null, null, false, false, Message: failure.Message),
            CliConnection connection => new RemoteInfo(true, connection.Endpoint.AbsoluteUri, connection.ProjectId,
                key is CliConnection, owner is CliConnection, connection.ProjectName == null ? null : await CliConnections.EmailAsync(connection, ct),
                connection.ProjectName),
        };
    }
}
