using System.Runtime.InteropServices;
using System.Text.Json;
using TerraScale.Hosting;

namespace TerraScale.Cli;

internal static class InfoCommand
{
    private sealed record AppInfo(string Folder, string Name, string Sdk, string? SdkChanges, string Preview, string? PreviewVersion);

    private sealed record RemoteInfo(bool Configured, string? Url, string? ProjectId, bool ApiKeySet, bool OwnerTokenSet);

    private sealed record Info(string Version, string Runtime, string Platform, string AppSdk, IReadOnlyList<string> AppSdkFiles, AppInfo? App, RemoteInfo Remote);

    internal static int WriteHelp()
    {
        Console.WriteLine("""
            ts info [folder] [--json]

            Show the ts version, runtime, bundled app SDK digest, local app and preview
            readiness, and remote environment configuration.
            """);
        return 0;
    }

    internal static async Task<int> RunAsync(string[] args, CancellationToken ct)
    {
        if (args is [_, "help"] || args.Skip(1).Any(static arg => arg is "--help" or "-h"))
        {
            return WriteHelp();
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

        if (info.Remote.Configured)
        {
            Console.WriteLine($"Remote  {info.Remote.Url}  project {info.Remote.ProjectId}  API key set{(info.Remote.OwnerTokenSet ? ", owner token set" : "")}");
        }
        else if (info.Remote.OwnerTokenSet && info.Remote.Url is not null)
        {
            Console.WriteLine($"Remote  {info.Remote.Url}  project {info.Remote.ProjectId}  owner token set (set TS_API_KEY for app/schema/branch commands)");
        }
        else
        {
            var notes = (info.Remote.ApiKeySet, info.Remote.OwnerTokenSet) switch
            {
                (true, true) => " TS_API_KEY and TS_OWNER_TOKEN are set.",
                (true, false) => " TS_API_KEY is set.",
                (false, true) => " TS_OWNER_TOKEN is set.",
                (false, false) => "",
            };
            Console.WriteLine($"Remote  not configured. Set TS_API_URL, TS_PROJECT_ID and TS_API_KEY (or TS_OWNER_TOKEN).{notes}");
        }
        return 0;
    }

    private static async Task<AppInfo?> AppAsync(string directory, CancellationToken ct)
    {
        if (!Directory.Exists(directory) || !Directory.EnumerateFiles(directory, "*.csproj").Any())
        {
            return null;
        }

        string name;
        try
        {
            name = await Program.ReadNameAsync(directory, allowDirectoryFallback: true, ct) ?? new DirectoryInfo(directory).Name;
        }
        catch (JsonException)
        {
            name = "(invalid terrascale.json)";
        }

        var sdk = await CliInfo.CheckSdkAsync(directory, ct);
        var (preview, version) = await PreviewAsync(directory, sdk, ct);
        return new AppInfo(directory, name,
            sdk.Current ? "matches this ts" : "differs", sdk.Current ? null : sdk.Describe(), preview, version);
    }

    private static async Task<(string State, string? Version)> PreviewAsync(string directory, SdkStatus sdk, CancellationToken ct) =>
        await BuildStore.ReadAsync(BuildStore.PreviewDirectory(directory), ct) switch
        {
            StampedComponent stamped => ((await BuildStore.VerifyPreviewAsync(directory, stamped.Stamp, sdk, ct)).Message, stamped.Stamp.Component),
            MissingStamp => ("none, run ts dev", null),
            HostingError error => (error.Message, null),
        };

    private static RemoteInfo Remote()
    {
        var keySet = Program.ReadEnv("TS_API_KEY", "TS_KEY", "TERRASCALE_API_KEY") is not null;
        var ownerSet = Program.ReadEnv("TS_OWNER_TOKEN", "TERRASCALE_TOKEN") is not null;
        if (Program.TryReadRemote(out var endpoint, out var projectId, out _))
        {
            return new RemoteInfo(true, endpoint.GetLeftPart(UriPartial.Path), projectId, keySet, ownerSet);
        }

        if (Program.TryReadRemote(out var ownerEndpoint, out var ownerProjectId, out _, owner: true))
        {
            return new RemoteInfo(false, ownerEndpoint.GetLeftPart(UriPartial.Path), ownerProjectId, keySet, ownerSet);
        }

        return new RemoteInfo(false, null, null, keySet, ownerSet);
    }
}
