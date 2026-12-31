using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using TerraScale;

namespace TerraScale.Cli;

internal static class FunctionsCommand
{
    private const string DefaultEnv = "production";
    private const int DefaultDevPort = 5081;
    private static readonly TimeSpan ReadyPoll = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ReadyWait = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions Pretty = new(Program.CompactJson) { WriteIndented = true };

    internal static int Help()
    {
        Console.WriteLine("""
            ts functions init [folder] [--name FN]
            ts functions dev [folder] [--port PORT]
            ts functions deploy [folder] [--name FN] [--env ENV] [--message MSG] [--create] [--no-activate] [--with-source] [--json]
            ts functions logs [fn] [--env ENV] [--handler H] [--status S] [--limit N] [--follow] [--json]
            ts functions secrets list [--env ENV] [--json]
            ts functions secrets set NAME [VALUE] [--env ENV] [--json]
            ts functions secrets delete NAME [--env ENV] [--yes] [--json]

            Run ts login. In CI, set TS_API_URL, TS_PROJECT_ID and TS_API_KEY.
            Omit VALUE in secrets set to read the secret from stdin instead of command arguments.
            JavaScript functions are in Alpha. Deploy uploads manifest.json and build/index.js.
            """);
        return 0;
    }

    internal static async Task<int> RunAsync(string[] args, CancellationToken ct)
    {
        if (args is [_] or [_, "help" or "--help" or "-h"])
        {
            return Help();
        }

        var action = args[1];
        if (action == "secrets")
        {
            return await RunSecretsAsync(args, ct);
        }

        var json = args.Skip(2).Any(static a => a == "--json");
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        string? target = null;
        for (var i = 2; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg is "--help" or "-h")
            {
                return Help();
            }

            if (!arg.StartsWith('-') && target is null)
            {
                target = arg;
                continue;
            }

            Program.SplitOption(arg, out var flag, out var inlineValue);
            var toggle = (flag == "--json" && action is "deploy" or "logs")
                || (flag is "--create" or "--no-activate" or "--with-source" && action == "deploy")
                || (flag == "--follow" && action == "logs");
            var valued = (flag == "--name" && action is "init" or "deploy")
                || (flag == "--port" && action == "dev")
                || (flag is "--env" or "--message" && action == "deploy")
                || (flag is "--env" or "--handler" or "--status" or "--limit" && action == "logs");
            if (toggle)
            {
                if (inlineValue is not null || !options.TryAdd(flag, ""))
                {
                    return Program.Error($"Check argument '{arg}'. Run ts functions help.", json);
                }
                continue;
            }

            if (!valued)
            {
                return Program.Error($"Check argument '{arg}'. Run ts functions help.", json);
            }

            var value = inlineValue ?? (i + 1 < args.Length && !args[i + 1].StartsWith('-') ? args[++i] : null);
            if (string.IsNullOrEmpty(value) || !options.TryAdd(flag, value))
            {
                return Program.Error($"Option '{flag}' requires a single value. Run ts functions help.", json);
            }
        }

        return action switch
        {
            "init" => await InitAsync(target ?? ".", options.GetValueOrDefault("--name"), ct),
            "dev" => await DevAsync(target ?? ".", options.GetValueOrDefault("--port"), ct),
            "deploy" => await DeployAsync(target ?? ".", options, json, ct),
            "logs" => await LogsAsync(target, options, json, ct),
            _ => Program.Error($"Unknown functions command '{action}'. Run ts functions help.", json, "unknown_command"),
        };
    }

    private static async Task<int> InitAsync(string folder, string? explicitName, CancellationToken ct)
    {
        var dir = Path.GetFullPath(folder);
        var name = (explicitName ?? new DirectoryInfo(dir).Name).Trim().ToLowerInvariant();
        if (!IsValidFunctionName(name))
        {
            return Program.Error("Use 1 to 63 lowercase letters, digits or hyphens, starting with a letter.");
        }

        var configPath = Path.Combine(dir, "terrascale.function.json");
        var entryPath = Path.Combine(dir, "index.js");
        if (File.Exists(configPath) || File.Exists(entryPath))
        {
            return Program.Error($"Refusing to overwrite existing files in '{dir}'.");
        }

        Directory.CreateDirectory(dir);
        var configJson = JsonSerializer.Serialize(new
        {
            name,
            entry = "index.js",
            handlers = new[] { new { name = "hello", trigger = "call" } },
            secrets = Array.Empty<string>(),
            databases = Array.Empty<string>(),
            buckets = Array.Empty<string>(),
            queues = Array.Empty<string>(),
        }, Pretty);
        await File.WriteAllTextAsync(configPath, configJson + "\n", Encoding.UTF8, ct);
        await File.WriteAllTextAsync(entryPath, """
            export async function hello(ctx, args) {
              ctx.log.info("hello called", { name: args?.name ?? null });
              return { message: `Hello, ${args?.name ?? "world"}` };
            }

            """, Encoding.UTF8, ct);
        Console.WriteLine($"Created {configPath}");
        Console.WriteLine($"Created {entryPath}");
        Console.WriteLine($"Next: ts functions dev {folder}  or  ts functions deploy {folder} --create");
        return 0;
    }

    private static async Task<int> DevAsync(string folder, string? rawPort, CancellationToken ct)
    {
        var port = DefaultDevPort;
        if (rawPort is not null && (!int.TryParse(rawPort, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535))
        {
            return Program.Error("Use --port followed by a port between 1 and 65535.");
        }

        var (dir, config, error) = await LoadConfigAsync(folder, null, ct);
        if (error is not null || config is null)
        {
            return Program.Error(error ?? "Could not read function config.");
        }

        var entryPath = Path.Combine(dir, config.Entry);
        if (!File.Exists(entryPath))
        {
            return Program.Error($"Entry file '{entryPath}' not found.");
        }

        var startInfo = new ProcessStartInfo("node")
        {
            UseShellExecute = false,
            WorkingDirectory = dir,
        };
        startInfo.ArgumentList.Add("--input-type=module");
        startInfo.ArgumentList.Add("-e");
        startInfo.ArgumentList.Add(FunctionsScripts.DevRunner);
        startInfo.Environment["TS_FN_DIR"] = dir;
        startInfo.Environment["TS_FN_ENTRY"] = config.Entry;
        startInfo.Environment["TS_FN_NAME"] = config.Name;
        startInfo.Environment["TS_FN_PORT"] = port.ToString(CultureInfo.InvariantCulture);
        using var process = Process.Start(startInfo);
        if (process is null)
        {
            return Program.Error("Could not start node. Install Node.js 20 or later.");
        }

        try
        {
            await process.WaitForExitAsync(ct);
            return process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (InvalidOperationException)
            {
            }

            return 130;
        }
    }

    private static async Task<int> DeployAsync(string folder, Dictionary<string, string> options, bool json, CancellationToken ct)
    {
        var (connection, exit) = await Program.RemoteAsync(json, ct);
        if (connection is null)
        {
            return exit;
        }
        var (endpoint, projectId, token) = connection;

        var (dir, config, error) = await LoadConfigAsync(folder, options.GetValueOrDefault("--name"), ct);
        if (error is not null || config is null)
        {
            return Program.Error(error ?? "Could not read function config.", json);
        }

        if (!IsValidFunctionName(config.Name))
        {
            return Program.Error("Use 1 to 63 lowercase letters, digits or hyphens, starting with a letter.", json);
        }

        var entryPath = Path.Combine(dir, config.Entry);
        if (!File.Exists(entryPath))
        {
            return Program.Error($"Entry file '{entryPath}' not found.", json);
        }

        var env = options.GetValueOrDefault("--env", DefaultEnv);
        var manifestBytes = await BuildManifestAsync(dir, entryPath, config, ct);
        if (manifestBytes is null)
        {
            return Program.Error("Could not build manifest.json. Add handlers to terrascale.function.json, provide manifest.json, or install Node.js.", json);
        }

        var moduleBytes = await File.ReadAllBytesAsync(entryPath, ct);
        byte[]? sourcesBytes = null;
        if (options.ContainsKey("--with-source"))
        {
            sourcesBytes = await TryPackSourcesAsync(dir, ct);
            if (sourcesBytes is null)
            {
                return Program.Error("--with-source requires tar and zstd on PATH.", json);
            }
        }

        var parts = new List<FunctionUploadPart>
        {
            new("index.js", FunctionPartRole.Module, moduleBytes, "application/javascript"),
        };
        var upload = new FunctionVersionUpload(manifestBytes, parts, sourcesBytes, options.GetValueOrDefault("--message"));
        using var client = new TerraScaleClient(new TerraScaleClientOptions { BaseUrl = endpoint, Token = token, MaxAttempts = 1 });
        if (options.ContainsKey("--create"))
        {
            var created = await client.Functions.CreateAsync(projectId, new CreateFunctionRequest(config.Name, FunctionCodeLanguage.JavaScript), ct);
            if (created is ApiFailure failure && failure.StatusCode != 409)
            {
                return Program.Error(failure.Message, json, failure.Code, failure.RequestId);
            }
        }

        var uploaded = await client.Functions.UploadVersionAsync(projectId, config.Name, upload, ct);
        if (uploaded is not FunctionVersionDetail version)
        {
            return uploaded switch
            {
                ApiFailure failure => Program.Error(failure.Message, json, failure.Code, failure.RequestId),
                FunctionVersionDetail => Program.Error("Upload failed.", json),
            };
        }

        var deadline = TimeProvider.System.GetUtcNow() + ReadyWait;
        while (version.State == FunctionVersionState.Preparing && TimeProvider.System.GetUtcNow() < deadline)
        {
            await Task.Delay(ReadyPoll, ct);
            if (await client.Functions.GetVersionAsync(projectId, config.Name, version.Id, ct) is FunctionVersionDetail polled)
            {
                version = polled;
            }
        }

        if (version.State != FunctionVersionState.Ready)
        {
            if (json)
            {
                Console.WriteLine(JsonSerializer.Serialize(new { function = config.Name, version = version.Id, state = version.State.ToString().ToLowerInvariant(), diagnostics = version.Diagnostics }, Pretty));
            }
            else
            {
                Console.Error.WriteLine($"Version {version.Id} ended in state {version.State}.");
                foreach (var diag in version.Diagnostics)
                {
                    Console.Error.WriteLine($"  {diag.Code}: {diag.Message}");
                }
            }

            return 1;
        }

        if (!options.ContainsKey("--no-activate"))
        {
            var activated = await client.Functions.ActivateAsync(projectId, config.Name, new ActivateFunctionVersionRequest(version.Id), env, ct);
            if (activated is ApiFailure activateFailure)
            {
                return Program.Error(activateFailure.Message, json, activateFailure.Code, activateFailure.RequestId);
            }
        }

        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                function = config.Name,
                version = version.Id,
                number = version.Number,
                environment = env,
                activated = !options.ContainsKey("--no-activate"),
                state = "ready",
            }, Program.CompactJson));
        }
        else
        {
            Console.WriteLine(options.ContainsKey("--no-activate")
                ? $"Uploaded {config.Name} v{version.Number} ({version.Id}). Activate with the API or console."
                : $"Deployed {config.Name} v{version.Number} ({version.Id}) to {env}.");
        }

        return 0;
    }

    private static async Task<int> LogsAsync(string? target, Dictionary<string, string> options, bool json, CancellationToken ct)
    {
        var (connection, exit) = await Program.RemoteAsync(json, ct);
        if (connection is null)
        {
            return exit;
        }
        var (endpoint, projectId, token) = connection;

        var fnName = target;
        if (fnName is null)
        {
            var (_, cfg, _) = await LoadConfigAsync(".", null, ct);
            fnName = cfg?.Name;
        }

        if (fnName is null || !IsValidFunctionName(fnName))
        {
            return Program.Error("Pass a valid function name or run inside a folder with terrascale.function.json.", json);
        }

        var follow = options.ContainsKey("--follow");
        var limit = 50;
        if (options.TryGetValue("--limit", out var rawLimit) && (!int.TryParse(rawLimit, NumberStyles.None, CultureInfo.InvariantCulture, out limit) || limit is < 1 or > 200))
        {
            return Program.Error("Use --limit between 1 and 200.", json);
        }

        using var http = new HttpClient { Timeout = follow ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var basePath = $"{endpoint.AbsoluteUri.TrimEnd('/')}/projects/{Uri.EscapeDataString(projectId)}/functions/{Uri.EscapeDataString(fnName)}";
        if (follow)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{basePath}/logs/stream");
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
            {
                return Program.Error(await resp.Content.ReadAsStringAsync(ct), json);
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            string? eventName = null;
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (line.StartsWith("event:", StringComparison.Ordinal))
                {
                    eventName = line[6..].Trim();
                }
                else if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    var data = line[5..].Trim();
                    if (json)
                    {
                        Console.WriteLine(data);
                    }
                    else if (eventName == "log")
                    {
                        using var doc = JsonDocument.Parse(data);
                        var r = doc.RootElement;
                        Console.WriteLine($"{Str(r, "at")} [{Str(r, "level")}] {Str(r, "handler")}: {Str(r, "message")}");
                    }
                    else if (eventName is "gap" or "missing")
                    {
                        Console.Error.WriteLine($"[{eventName}] {data}");
                    }
                }
                else if (line.Length == 0)
                {
                    eventName = null;
                }
            }

            return 0;
        }

        var query = new List<string> { $"limit={limit.ToString(CultureInfo.InvariantCulture)}" };
        if (options.TryGetValue("--env", out var env))
        {
            query.Add($"environment={Uri.EscapeDataString(env)}");
        }
        if (options.TryGetValue("--handler", out var handler))
        {
            query.Add($"handler={Uri.EscapeDataString(handler)}");
        }
        if (options.TryGetValue("--status", out var status))
        {
            query.Add($"status={Uri.EscapeDataString(status)}");
        }
        using var response = await http.GetAsync($"{basePath}/invocations?{string.Join('&', query)}", ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            return Program.Error(body, json);
        }

        if (json)
        {
            Console.WriteLine(body);
            return 0;
        }

        using var parsed = JsonDocument.Parse(body);
        if (!parsed.RootElement.TryGetProperty("items", out var items) || items.GetArrayLength() == 0)
        {
            Console.WriteLine("No invocations found.");
            return 0;
        }

        foreach (var item in items.EnumerateArray())
        {
            var ms = item.TryGetProperty("durationMs", out var d) ? $"{d.GetRawText()}ms" : "-";
            Console.WriteLine($"{Str(item, "startedAt")}  {Str(item, "status"),-14}  {Str(item, "trigger"),-8}  {Str(item, "handler"),-16}  {ms,8}  {Str(item, "id")}");
        }

        return 0;
    }

    private static async Task<int> RunSecretsAsync(string[] args, CancellationToken ct)
    {
        if (args.Length < 3 || args[2] is "help" or "--help" or "-h")
        {
            return Help();
        }

        var sub = args[2];
        var json = args.Skip(3).Any(static a => a == "--json");
        var env = DefaultEnv;
        var yes = false;
        var positionals = new List<string>(2);
        for (var i = 3; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--json")
            {
                continue;
            }
            if (arg == "--yes" && sub == "delete")
            {
                yes = true;
                continue;
            }
            Program.SplitOption(arg, out var flag, out var inlineValue);
            if (flag == "--env")
            {
                env = inlineValue ?? (i + 1 < args.Length ? args[++i] : "");
                if (string.IsNullOrWhiteSpace(env))
                {
                    return Program.Error("Option '--env' requires a value.", json);
                }
                continue;
            }
            if (arg.StartsWith('-'))
            {
                return Program.Error($"Check argument '{arg}'. Run ts functions help.", json);
            }
            positionals.Add(arg);
        }

        var (connection, exit) = await Program.RemoteAsync(json, ct);
        if (connection is null)
        {
            return exit;
        }
        var (endpoint, projectId, token) = connection;

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var root = $"{endpoint.AbsoluteUri.TrimEnd('/')}/projects/{Uri.EscapeDataString(projectId)}/function-secrets";
        if (sub == "list" && positionals.Count == 0)
        {
            var url = $"{root}?environment={Uri.EscapeDataString(env)}";
            using var resp = await http.GetAsync(url, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                return Program.Error(body, json);
            }
            if (json)
            {
                Console.WriteLine(body);
                return 0;
            }
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("items", out var items) || items.GetArrayLength() == 0)
            {
                Console.WriteLine($"No secrets in {env}.");
                return 0;
            }
            foreach (var item in items.EnumerateArray())
            {
                Console.WriteLine($"{Str(item, "name"),-32}  {Str(item, "environment"),-12}  updated {Str(item, "updatedAt")}");
            }
            return 0;
        }

        if (sub == "set" && positionals.Count is 1 or 2)
        {
            var secretName = positionals[0];
            if (positionals.Count == 1 && !Console.IsInputRedirected && !Program.Interactive(json))
            {
                return Program.Error("Pipe the secret value on stdin.", json);
            }
            var secretValue = positionals.Count == 2 ? positionals[1] : (await Console.In.ReadToEndAsync(ct)).TrimEnd('\r', '\n');
            if (secretValue.Length == 0)
            {
                return Program.Error("Provide a secret value as an argument or on stdin.", json);
            }
            var payload = JsonSerializer.Serialize(new { value = secretValue }, Program.CompactJson);
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var resp = await http.PutAsync($"{root}/{Uri.EscapeDataString(env)}/{Uri.EscapeDataString(secretName)}", content, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                return Program.Error(body, json);
            }
            Console.WriteLine(json ? body : $"Set secret {secretName} in {env}.");
            return 0;
        }

        if (sub == "delete" && positionals.Count == 1)
        {
            if (!yes)
            {
                return Program.Error($"Run ts functions secrets delete {positionals[0]} --env {env} --yes.", json);
            }
            using var resp = await http.DeleteAsync($"{root}/{Uri.EscapeDataString(env)}/{Uri.EscapeDataString(positionals[0])}", ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                return Program.Error(body, json);
            }
            Console.WriteLine(json ? body : $"Deleted secret {positionals[0]} from {env}.");
            return 0;
        }

        return Program.Error("Use ts functions secrets list|set|delete. Run ts functions help.", json);
    }

    private sealed record FunctionConfig(string Name, string Entry, JsonElement? RawManifest);

    private static async Task<(string Dir, FunctionConfig? Config, string? Error)> LoadConfigAsync(string folder, string? overrideName, CancellationToken ct)
    {
        var dir = Path.GetFullPath(folder);
        var configPath = Path.Combine(dir, "terrascale.function.json");
        if (!File.Exists(configPath))
        {
            var entry = File.Exists(Path.Combine(dir, "index.js")) ? "index.js" : File.Exists(Path.Combine(dir, "index.mjs")) ? "index.mjs" : null;
            if (entry is null)
            {
                return (dir, null, $"No terrascale.function.json or index.js found in '{dir}'. Run ts functions init.");
            }
            var fallbackName = (overrideName ?? new DirectoryInfo(dir).Name).Trim().ToLowerInvariant();
            return (dir, new FunctionConfig(fallbackName, entry, null), null);
        }

        await using var stream = File.OpenRead(configPath);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return (dir, null, "terrascale.function.json must be a JSON object.");
        }
        var name = overrideName ?? (root.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : new DirectoryInfo(dir).Name);
        var entryFile = root.TryGetProperty("entry", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString()! : "index.js";
        return (dir, new FunctionConfig(name, entryFile, root.Clone()), null);
    }

    private static async Task<byte[]?> BuildManifestAsync(string dir, string entryPath, FunctionConfig config, CancellationToken ct)
    {
        var manifestPath = Path.Combine(dir, "manifest.json");
        if (File.Exists(manifestPath))
        {
            return await File.ReadAllBytesAsync(manifestPath, ct);
        }

        if (config.RawManifest is { } raw && raw.TryGetProperty("handlers", out var handlers) && handlers.ValueKind == JsonValueKind.Array && handlers.GetArrayLength() > 0)
        {
            return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                formatVersion = 1,
                language = "javascript",
                handlers,
                secrets = raw.TryGetProperty("secrets", out var s) ? s : JsonElement.Parse("[]"),
                databases = raw.TryGetProperty("databases", out var d) ? d : JsonElement.Parse("[]"),
                buckets = raw.TryGetProperty("buckets", out var b) ? b : JsonElement.Parse("[]"),
                queues = raw.TryGetProperty("queues", out var q) ? q : JsonElement.Parse("[]"),
            }, Program.CompactJson));
        }

        var startInfo = new ProcessStartInfo("node")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = dir,
        };
        startInfo.ArgumentList.Add("--input-type=module");
        startInfo.ArgumentList.Add("-e");
        startInfo.ArgumentList.Add(FunctionsScripts.InspectManifest);
        startInfo.Environment["TS_FN_ENTRY"] = entryPath;
        using var process = Process.Start(startInfo);
        if (process is null)
        {
            return null;
        }
        var output = await process.StandardOutput.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        return process.ExitCode == 0 && output.Length > 0 ? Encoding.UTF8.GetBytes(output) : null;
    }

    private static async Task<byte[]?> TryPackSourcesAsync(string dir, CancellationToken ct)
    {
        var archivePath = Path.Combine(Path.GetTempPath(), $"ts-fn-src-{Guid.NewGuid():N}.tar.zst");
        try
        {
            var startInfo = new ProcessStartInfo("tar")
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                WorkingDirectory = dir,
            };
            startInfo.ArgumentList.Add("--zstd");
            startInfo.ArgumentList.Add("-cf");
            startInfo.ArgumentList.Add(archivePath);
            startInfo.ArgumentList.Add("--exclude=node_modules");
            startInfo.ArgumentList.Add("--exclude=.git");
            startInfo.ArgumentList.Add(".");
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return null;
            }
            await process.WaitForExitAsync(ct);
            return process.ExitCode == 0 && File.Exists(archivePath) ? await File.ReadAllBytesAsync(archivePath, ct) : null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
        finally
        {
            try
            {
                if (File.Exists(archivePath))
                {
                    File.Delete(archivePath);
                }
            }
            catch (IOException)
            {
            }
        }
    }

    private static bool IsValidFunctionName(string name) =>
        name.Length is >= 1 and <= 63
        && char.IsAsciiLetterLower(name[0])
        && name.All(static c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');

    private static string Str(JsonElement obj, string property) =>
        obj.TryGetProperty(property, out var value) ? (value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.GetRawText()) : "";
}
