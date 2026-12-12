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

    private static readonly string[] SdkFiles = ["App.props", "application.wit", "Request.cs", "AppDate.cs", "StateTable.cs", "Documents.cs", "Storage.cs", "Wire.cs", "UI.cs"];

    internal static async Task<int> CreateAsync(string directory, string name, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!AppOrigins.IsValidName(name))
        {
            Console.Error.WriteLine("Use 1–32 lowercase letters, digits or hyphens. Start with a letter and end with a letter or digit.");
            return 1;
        }

        var created = new Stack<FileSystemInfo>();
        try
        {
            var root = Directory.CreateDirectory(directory);
            if (root.EnumerateFileSystemInfos().Any())
            {
                Console.Error.WriteLine($"The directory '{root.FullName}' is not empty. Choose a new or empty directory.");
                return 1;
            }

            await WriteAsync(root, "app.csproj", Project);
            await WriteAsync(root, "global.json", GlobalJson);
            await WriteAsync(root, ".gitignore", "bin/\nobj/\n.terrascale-data/\n*.user\n*.suo\n.DS_Store\n");
            await WriteAsync(root, "terrascale.json", JsonSerializer.Serialize(new { name }, HostingJson.Options) + "\n");
            await WriteAsync(root, "App.cs", await ReadAsync("Starter.cs", ct));

            var sdk = root.CreateSubdirectory("TerraScale");
            created.Push(sdk);
            foreach (var file in SdkFiles)
            {
                await WriteAsync(sdk, file, await ReadAsync($"Sdk.{file}", ct));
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

    private static async Task<string> ReadAsync(string resource, CancellationToken ct)
    {
        using var stream = typeof(Scaffold).Assembly.GetManifestResourceStream(resource)
            ?? throw new IOException($"Missing template '{resource}'. Reinstall the TerraScale CLI.");
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync(ct);
    }
}
