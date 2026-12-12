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

    internal static async Task<int> CreateAsync(string directory, string name, string template, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!AppOrigins.IsValidName(name))
        {
            Console.Error.WriteLine("Use 1–32 lowercase letters, digits or hyphens. Start with a letter and end with a letter or digit.");
            return 1;
        }

        if (template is not ("csharp-wasm" or "rust-wasm" or "typescript" or "rust" or "csharp"))
        {
            return Program.Error("Choose a template from csharp-wasm, rust-wasm, typescript, rust or csharp.");
        }

        var wasm = template is "csharp-wasm" or "rust-wasm";
        var created = new Stack<FileSystemInfo>();
        try
        {
            var root = Directory.CreateDirectory(directory);
            if (root.EnumerateFileSystemInfos().Any())
            {
                Console.Error.WriteLine($"The directory '{root.FullName}' is not empty. Choose a new or empty directory.");
                return 1;
            }

            await WriteAsync(root, ".gitignore", "bin/\nobj/\ntarget/\nnode_modules/\n.terrascale-data/\n*.user\n*.suo\n.DS_Store\n.env\n.env.*\n");
            if (wasm)
            {
                await WriteAsync(root, "terrascale.json", JsonSerializer.Serialize(new { name }, HostingJson.Options) + "\n");
            }
            else
            {
                await WriteAsync(root, "terrascale.toml", StackProject(name));
                await WriteAsync(root, ".dockerignore", ".git\n.env*\n.terrascale-data\n**/bin\n**/obj\ntarget\nnode_modules\n");
            }

            if (template == "csharp-wasm")
            {
                await WriteAsync(root, "app.csproj", Project);
                await WriteAsync(root, "global.json", GlobalJson);
                await WriteAsync(root, "App.cs", await ReadAsync("Starter.cs", ct));
                var sdk = root.CreateSubdirectory("TerraScale");
                created.Push(sdk);
                foreach (var file in SdkFiles)
                {
                    await WriteAsync(sdk, file, await ReadAsync($"Sdk.{file}", ct));
                }
            }
            else
            {
                var prefix = $"templates/{template}/";
                var resources = typeof(Scaffold).Assembly.GetManifestResourceNames()
                    .Where(resource => resource.Replace('\\', '/').StartsWith(prefix, StringComparison.Ordinal)).ToArray();
                if (resources.Length == 0)
                {
                    throw new IOException($"Missing template '{template}'. Reinstall the TerraScale CLI.");
                }
                foreach (var resource in resources)
                {
                    var file = resource[prefix.Length..].Replace('\\', '/');
                    var folder = root;
                    foreach (var part in file.Split('/').SkipLast(1))
                    {
                        var path = Path.Combine(folder.FullName, part);
                        if (Directory.Exists(path))
                        {
                            folder = new DirectoryInfo(path);
                        }
                        else
                        {
                            folder = folder.CreateSubdirectory(part);
                            created.Push(folder);
                        }
                    }
                    await WriteAsync(folder, Path.GetFileName(file), await ReadAsync(resource, ct));
                }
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

        Console.WriteLine($"Created {template} app '{name}' in '{directory}'.");
        if (template == "rust-wasm")
        {
            Console.WriteLine("Requires wasm-tools on PATH and the Rust target wasm32-unknown-unknown.");
        }
        Console.WriteLine(wasm ? "Run ts dev from that directory to get started." :
            "Run ts dev from that directory with Docker, Buildx and Compose installed.");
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

    private static string StackProject(string name) => $$"""
        name = "{{name}}"
        regions = ["gru"]

        [services.web]
        image = "localhost/{{name}}:dev"
        port = 8080
        ready_path = "/health/ready"
        cpu_milli = 500
        memory_mib = 256

        """;

    private static async Task<string> ReadAsync(string resource, CancellationToken ct)
    {
        using var stream = typeof(Scaffold).Assembly.GetManifestResourceStream(resource)
            ?? throw new IOException($"Missing template '{resource}'. Reinstall the TerraScale CLI.");
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync(ct);
    }
}
