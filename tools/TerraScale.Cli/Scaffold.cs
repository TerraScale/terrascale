using System.Text;
using System.Text.Json;
using TerraScale.Hosting;

namespace TerraScale.Cli;

internal static class Scaffold
{
    private const string Project = """
        <Project Sdk="NetWasm.Sdk/0.16.1">
          <Import Project="TerraScale/App.props" />
        </Project>

        """;

    private const string GlobalJson = """
        {
          "sdk": {
            "version": "11.0.100",
            "rollForward": "latestFeature"
          }
        }

        """;

    internal static async Task<int> CreateAsync(string directory, string name, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (CliInfo.SdkFiles.Count == 0)
        {
            Console.Error.WriteLine("The app SDK is missing from this ts build. Reinstall the TerraScale CLI.");
            return 1;
        }
        if (!AppOrigins.IsValidName(name))
        {
            Console.Error.WriteLine("Use 1–32 lowercase letters, digits or hyphens. Start with a letter and end with a letter or digit.");
            return 1;
        }

        var created = new Stack<FileSystemInfo>();
        try
        {
            var existed = Directory.Exists(directory);
            var root = Directory.CreateDirectory(directory);
            if (!existed)
            {
                created.Push(root);
            }
            if (root.EnumerateFileSystemInfos().Any())
            {
                Console.Error.WriteLine($"The directory '{root.FullName}' is not empty. Choose a new or empty directory.");
                return 1;
            }

            await WriteAsync(root, "app.csproj", Project);
            await WriteAsync(root, "global.json", GlobalJson);
            await WriteAsync(root, ".gitignore", "bin/\nobj/\n.terrascale-data/\n*.user\n*.suo\n.DS_Store\n");
            await WriteAsync(root, "terrascale.json", JsonSerializer.Serialize(new { name }, HostingJson.Options) + "\n");
            await WriteAsync(root, "App.cs", CliInfo.ReadResource("Starter.cs"));

            var sdk = root.CreateSubdirectory("TerraScale");
            created.Push(sdk);
            foreach (var file in CliInfo.SdkFiles)
            {
                await WriteAsync(sdk, file, CliInfo.ReadSdkFile(file));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or OperationCanceledException)
        {
            foreach (var entry in created)
            {
                try
                {
                    entry.Delete();
                }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine($"Could not remove '{entry.FullName}'. {cleanup.Message}");
                }
            }

            ct.ThrowIfCancellationRequested();
            Console.Error.WriteLine($"Could not create '{name}'. {error.Message}");
            return 1;
        }

        Console.WriteLine($"Created '{name}' in '{directory}'. Run ts dev from that directory and edit App.cs to get started.");
        return 0;

        async Task WriteAsync(DirectoryInfo folder, string file, string content)
        {
            ct.ThrowIfCancellationRequested();
            var target = new FileInfo(Path.Combine(folder.FullName, file));
            await using var stream = new FileStream(
                target.FullName, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true);
            created.Push(target);
            await stream.WriteAsync(Encoding.UTF8.GetBytes(content), ct);
        }
    }

    internal static async Task<int> UpdateSdkAsync(string directory, CancellationToken ct)
    {
        var root = Path.GetFullPath(directory);
        if (!Directory.Exists(root))
        {
            Console.Error.WriteLine($"App folder not found: '{root}'.");
            return 1;
        }

        if (!Directory.EnumerateFiles(root, "*.csproj").Any())
        {
            Console.Error.WriteLine($"No app project found in '{root}'. Run ts sdk update in an app created with ts new.");
            return 1;
        }

        var status = await CliInfo.CheckSdkAsync(root, ct);
        if (status.Current)
        {
            Console.WriteLine($"TerraScale/ already matches the app SDK bundled with ts {CliInfo.Version}.");
            return 0;
        }

        var folder = Directory.CreateDirectory(Path.Combine(root, "TerraScale")).FullName;
        foreach (var file in status.Missing.Concat(status.Changed))
        {
            await AppBuild.SaveAsync(Path.Combine(folder, file), Encoding.UTF8.GetBytes(CliInfo.ReadSdkFile(file)), ct);
            Console.WriteLine($"Updated TerraScale/{file}");
        }

        Console.WriteLine("Run ts dev or ts build to rebuild with the updated SDK.");
        return 0;
    }
}
