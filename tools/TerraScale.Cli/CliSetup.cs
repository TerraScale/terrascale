using System.Globalization;
using System.Text;
using System.Text.Json;
using TerraScale.Hosting;

namespace TerraScale.Cli;

internal static class CliSetup
{
    private const string InitUsage = "Run ts init [--image IMAGE] [--name NAME] [--regions gru,fra] [--port 8080] [--health /health/ready].";
    private const string LoginUsage = "Run ts login --url URL --project ID [--key-stdin].";

    internal static async Task<int> RunAsync(string[] args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var command = args[0];
        var usage = command switch
        {
            "init" => InitUsage,
            "login" => LoginUsage,
            "logout" => "Run ts logout to clear the saved project profile.",
            _ => "Run ts help.",
        };
        if (args.Length == 2 && args[1] is "--help" or "-h")
        {
            Console.WriteLine(usage);
            return 0;
        }

        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 1; i < args.Length; i++)
        {
            var flag = args[i];
            var toggle = command == "login" && flag == "--key-stdin";
            var valued = (command == "init" && flag is "--image" or "--name" or "--regions" or "--port" or "--health")
                || (command == "login" && flag is "--url" or "--project");
            if ((!toggle && (!valued || i + 1 >= args.Length || args[i + 1].StartsWith('-')))
                || !options.TryAdd(flag, toggle ? "" : args[++i]))
            {
                return Program.Error(usage);
            }
        }
        return command switch
        {
            "init" => await InitAsync(options, ct),
            "login" => await LoginAsync(options, ct),
            "logout" => CliProfile.Logout(),
            _ => Program.Error(usage),
        };
    }

    private static async Task<int> InitAsync(Dictionary<string, string> options, CancellationToken ct)
    {
        if (File.Exists("terrascale.json") || StackCommands.Detect(["deploy"]))
        {
            return Program.Error("A project manifest already exists. For Compose, use ts validate --file FILE.");
        }
        var name = options.GetValueOrDefault("--name", new DirectoryInfo(".").Name.ToLowerInvariant());
        var dockerfile = File.Exists("Dockerfile");
        if (!options.TryGetValue("--image", out var image))
        {
            if (!dockerfile)
            {
                return Program.Error("Use ts init in a folder with a Dockerfile or specify --image IMAGE.");
            }
            image = $"localhost/{name}:dev";
        }
        var regions = options.GetValueOrDefault("--regions", "gru").Split(',', StringSplitOptions.TrimEntries);
        var health = options.GetValueOrDefault("--health", "/health/ready");
        if (!int.TryParse(options.GetValueOrDefault("--port", "8080"), NumberStyles.None, CultureInfo.InvariantCulture, out var port))
        {
            return Program.Error("Use --port followed by a port from 1 to 65535.");
        }
        var spec = new StackSpec(name, regions, [new StackService("web", image, port, health)]);
        if (StackRules.Check(spec, false) is { } problem)
        {
            return Program.Error(problem);
        }

        var manifest = $$"""
            name = "{{name}}"
            regions = {{JsonSerializer.Serialize(regions, HostingJson.Options)}}

            [services.web]
            image = "{{image}}"
            port = {{port.ToString(CultureInfo.InvariantCulture)}}
            ready_path = "{{health}}"

            """;
        const string file = "terrascale.toml";
        var temporary = Path.GetRandomFileName();
        var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true);
        try
        {
            await using (output)
            {
                await output.WriteAsync(Encoding.UTF8.GetBytes(manifest), ct);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, file, overwrite: false);
        }
        finally
        {
            File.Delete(temporary);
        }
        var local = dockerfile && image == $"localhost/{name}:dev";
        var preview = local ? "ts dev" : "ts dev --no-build";
        Console.WriteLine($"Created {file} for {name}. Run ts validate, then {preview} to test locally.");
        if (StackRules.Check(spec, true) is not null)
        {
            Console.WriteLine(local ? "Deploy with ts deploy --publish HOST/REPO --wait."
                : "Use an immutable image digest before deploying to a production worker.");
        }
        return 0;
    }

    private static async Task<int> LoginAsync(Dictionary<string, string> options, CancellationToken ct)
    {
        if (!options.TryGetValue("--url", out var url) || !options.TryGetValue("--project", out var project))
        {
            return Program.Error(LoginUsage);
        }
        if (!CliProfile.ValidTarget(url, project, out var endpoint))
        {
            return Program.Error("Specify an HTTPS API URL or loopback HTTP URL and a project ID.");
        }
        if (Console.IsInputRedirected != options.ContainsKey("--key-stdin"))
        {
            return Program.Error("Use --key-stdin with a pipe or redirected file. Omit it to enter a hidden key at the prompt.");
        }
        var key = await ReadKeyAsync(ct);
        if (key is null)
        {
            return 130;
        }
        if (!CliProfile.ValidKey(key))
        {
            return Program.Error("Provide a single API key without whitespace.");
        }
        return await CliProfile.SaveAsync(new CliConnection(endpoint, project, key), ct);
    }

    private static async ValueTask<string?> ReadKeyAsync(CancellationToken ct)
    {
        var buffer = new char[CliProfile.MaxKeyLength + 3];
        var interactive = !Console.IsInputRedirected;
        var previous = interactive && Console.TreatControlCAsInput;
        try
        {
            if (!interactive)
            {
                var count = await Console.In.ReadBlockAsync(buffer.AsMemory(), ct);
                if (count > 0 && buffer[count - 1] == '\n')
                {
                    count--;
                    if (count > 0 && buffer[count - 1] == '\r')
                    {
                        count--;
                    }
                }
                return new string(buffer, 0, count);
            }
            Console.TreatControlCAsInput = true;
            Console.Error.Write("Project API key (hidden): ");
            var length = 0;
            while (length < buffer.Length)
            {
                ct.ThrowIfCancellationRequested();
                var key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Enter)
                {
                    return new string(buffer, 0, length);
                }
                if (key.Key == ConsoleKey.Escape || key.KeyChar is '\u0003' or '\u0004')
                {
                    return null;
                }
                if (key.Key == ConsoleKey.Backspace)
                {
                    length = Math.Max(0, length - 1);
                }
                else if (!char.IsControl(key.KeyChar))
                {
                    buffer[length++] = key.KeyChar;
                }
            }
            return "";
        }
        finally
        {
            Array.Clear(buffer);
            if (interactive)
            {
                Console.TreatControlCAsInput = previous;
                Console.Error.WriteLine();
            }
        }
    }
}
