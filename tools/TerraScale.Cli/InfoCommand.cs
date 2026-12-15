using System.Runtime.InteropServices;
using System.Text.Json;
using TerraScale.Hosting;

namespace TerraScale.Cli;

internal static class InfoCommand
{
    private sealed record AppInfo(string Folder, string Name, string Sdk, string? SdkChanges, string Preview, string? PreviewVersion);

    private sealed record RemoteInfo(bool Configured, string? Url, string? ProjectId, bool ApiKeySet);

    private sealed record Info(string Version, string Runtime, string Platform, string AppSdk, IReadOnlyList<string> AppSdkFiles, AppInfo? App, RemoteInfo Remote);

    internal static async Task<int> RunAsync(string[] args, CancellationToken ct)
    {
        var json = args.Contains("--json", StringComparer.Ordinal);
        var targets = args.Skip(1).Where(arg => arg != "--json").ToArray();
        if (targets.Length > 1 || targets.Any(arg => arg.StartsWith('-')))
        {
            return Program.Error("Run ts info [folder] [--json].");
        }

        var directory = Path.GetFullPath(targets.FirstOrDefault() ?? ".");
        var info = new Info(
            CliInfo.Version,
            RuntimeInformation.FrameworkDescription,
            RuntimeInformation.RuntimeIdentifier,
            CliInfo.Sdk,
            CliInfo.SdkFiles,
            await AppAsync(directory, ct),
            Remote());

        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(info, HostingJson.Options));
            return 0;
        }

        Console.WriteLine($"ts {info.Version}");
        Console.WriteLine($"Runtime  {info.Runtime} ({info.Platform})");
        Console.WriteLine($"App SDK  {info.AppSdk[..12]}  {info.AppSdkFiles.Count} files");
        if (info.App is { } app)
        {
            Console.WriteLine($"App  {app.Name}  {app.Folder}");
            Console.WriteLine($"App SDK in TerraScale/  {app.Sdk}{(app.SdkChanges is { } changes ? $": {changes}. Run ts sdk update." : "")}");
            Console.WriteLine($"Preview  {app.Preview}{(app.PreviewVersion is { } version ? $"  {version}" : "")}");
        }
        else
        {
            Console.WriteLine("App  none (no .csproj in this folder)");
        }

        Console.WriteLine(info.Remote.Configured
            ? $"Remote  {info.Remote.Url}  project {info.Remote.ProjectId}  API key set"
            : $"Remote  not configured. Set TS_API_URL, TS_PROJECT_ID and TS_API_KEY.{(info.Remote.ApiKeySet ? " TS_API_KEY is set." : "")}");
        return 0;
    }

    private static async Task<AppInfo?> AppAsync(string directory, CancellationToken ct)
    {
        if (!Directory.Exists(directory) || !Directory.EnumerateFiles(directory, "*.csproj").Any())
        {
            return null;
        }

        var sdk = await CliInfo.CheckSdkAsync(directory, ct);
        var (preview, version) = await PreviewAsync(directory, ct);
        return new AppInfo(directory, await Program.ReadNameAsync(directory, ct),
            sdk.Current ? "matches this ts" : "differs", sdk.Current ? null : sdk.Describe(), preview, version);
    }

    private static async Task<(string State, string? Version)> PreviewAsync(string directory, CancellationToken ct) =>
        await BuildStore.ReadAsync(BuildStore.PreviewDirectory(directory), ct) switch
        {
            StampedComponent stamped => (await PreviewStateAsync(directory, stamped.Stamp, ct), stamped.Stamp.Component),
            MissingStamp => ("none, run ts dev", null),
            HostingError error => (error.Message, null),
        };

    private static async Task<string> PreviewStateAsync(string directory, BuildStamp stamp, CancellationToken ct)
    {
        if (stamp.Cli != CliInfo.Version)
        {
            return $"built by ts {stamp.Cli}, run ts dev again";
        }

        return await AppSources.FingerprintAsync(directory, ct) == stamp.Sources
            ? $"ready for ts deploy --preview, built {stamp.BuiltAt:u}"
            : "sources changed since the last ts dev build";
    }

    private static RemoteInfo Remote()
    {
        var keySet = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TS_API_KEY"));
        return Program.TryReadRemote(out var endpoint, out var projectId, out _)
            ? new RemoteInfo(true, endpoint.GetLeftPart(UriPartial.Path), projectId, keySet)
            : new RemoteInfo(false, null, null, keySet);
    }
}
