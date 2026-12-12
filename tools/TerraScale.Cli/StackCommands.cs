using System.Text.Json;
using TerraScale.Sdk;
using HostingError = TerraScale.Hosting.HostingError;
using HostingJson = TerraScale.Hosting.HostingJson;
using StackRules = TerraScale.Hosting.StackRules;
using Manifest = TerraScale.Hosting.StackSpec;

namespace TerraScale.Cli;

internal static class StackCommands
{
    private const string HelpText = """
        ts stack validate [folder] [--file FILE]         Check a TOML or Compose manifest
        ts stack dev [folder] [--port PORT]             Run one local replica with Compose
        ts stack build [folder]                         Build localhost/<name>:dev from Dockerfile
        ts stack deploy [folder] [--file FILE] [--wait] Deploy to all requested regions
        ts stack list                                   List stacks
        ts stack status [name] [--file FILE]            Show region health and versions
        ts stack rollback [name] [--file FILE] [--version SHA]
                                                        Restore a whole release
        ts stack delete NAME --yes [--wait]             Stop services and retain volumes

        Run dev with --no-build for prebuilt images or --secrets-file FILE for local aliases.
        Use --https for local TLS. --ready-url URL waits for a specific local page.
        Deploy supports --create-only. Deploy and rollback support --expected-version SHA.
        Use --publish HOST/REPO to build and push the web image during deploy.
        Optionally pass --platform linux/amd64,linux/arm64 to publish both architectures.
        Use --wait to wait for readiness or shutdown. Add --json for machine-readable results.
        """;

    private static readonly string[] Files = ["terrascale.toml", "compose.yaml", "compose.yml", "docker-compose.yaml", "docker-compose.yml"];

    public static bool Detect(string[] args)
    {
        if (args[0] is "stack" or "validate")
        {
            return true;
        }
        if (args[0] is "status" or "rollback")
        {
            if (args.Contains("--file"))
            {
                return true;
            }
            return (args.Length == 1 || args[1].StartsWith('-')) && !args.Contains("--name")
                && !File.Exists("terrascale.json") && Discover(".") is not null;
        }
        if (args[0] is not ("dev" or "build" or "deploy") || args.Contains("--wasm") || args.Contains("--preview"))
        {
            return false;
        }

        if (args.Contains("--file") || args.Contains("--publish") || args.Contains("--platform"))
        {
            return true;
        }
        var directory = ".";
        for (var i = 1; i < args.Length; i++)
        {
            if (!args[i].StartsWith('-'))
            {
                directory = args[i];
                break;
            }
            if (args[i] is "--port" or "--ready-url" or "--secrets-file" or "--expected-version")
            {
                i++;
            }
            else if (args[i] is not ("--json" or "--no-build" or "--https" or "--create-only" or "--wait" or "--help" or "-h"))
            {
                return false;
            }
        }
        return Discover(directory) is not null && !File.Exists(Path.Combine(directory, "terrascale.json"));
    }

    private static string? Discover(string directory) =>
        Files.Select(name => Path.Combine(directory, name)).FirstOrDefault(File.Exists);

    public static async Task<int> RunAsync(string[] args, CancellationToken ct)
    {
        if (args[0] == "stack")
        {
            args = args[1..];
        }
        if (args.Length == 0 || args[0] is "help" or "--help" or "-h")
        {
            Console.WriteLine(HelpText);
            return 0;
        }

        var command = args[0];
        if (command is not ("dev" or "build" or "validate" or "deploy" or "status" or "list" or "rollback" or "delete"))
        {
            return Program.Error("Unknown stack command. Run ts stack help.");
        }
        if (args.AsSpan(1).Contains("--help") || args.AsSpan(1).Contains("-h"))
        {
            Console.WriteLine(HelpText);
            return 0;
        }

        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        string? target = null;
        var manifestCommand = command is "dev" or "build" or "validate" or "deploy";
        for (var i = 1; i < args.Length; i++)
        {
            var key = args[i];
            if (!key.StartsWith('-') && target is null && command != "list")
            {
                target = key;
                continue;
            }

            var toggle = (key == "--json" && command is not ("dev" or "build")) || (key == "--yes" && command == "delete")
                || (key is "--no-build" or "--https" && command == "dev")
                || (key == "--create-only" && command == "deploy") || (key == "--wait" && command is "deploy" or "rollback" or "delete");
            var valued = (key is "--publish" or "--platform" && command == "deploy")
                || (key == "--file" && (manifestCommand || command is "status" or "rollback"))
                || (key == "--version" && command == "rollback")
                || (key is "--port" or "--secrets-file" or "--ready-url" && command == "dev")
                || (key == "--expected-version" && command is "deploy" or "rollback");
            if ((!toggle && (!valued || i + 1 >= args.Length || args[i + 1].StartsWith('-')))
                || !options.TryAdd(key, toggle ? "" : args[++i]))
            {
                return Program.Error("Check the arguments. Run ts stack help.");
            }
        }

        var expected = options.GetValueOrDefault("--expected-version");
        var version = options.GetValueOrDefault("--version");
        var createOnly = options.ContainsKey("--create-only");
        var json = options.ContainsKey("--json");
        if ((expected is not null && (createOnly || !StackRules.ValidVersion(expected)))
            || (version is not null && !StackRules.ValidVersion(version)))
        {
            return Error("Use a full SHA-256 version and choose either --create-only or --expected-version.", json);
        }
        if (command == "delete" && (target is null || !options.ContainsKey("--yes")))
        {
            return Error("Run ts stack delete NAME --yes. Data volumes will remain on the host.", json);
        }

        if (options.ContainsKey("--platform") && !options.ContainsKey("--publish"))
        {
            return Error("Use --platform with --publish HOST/REPO.", json);
        }

        string? directory = null;
        Manifest? manifest = null;
        StackBuild? build = null;
        var useFile = options.ContainsKey("--file");
        if (manifestCommand || useFile || (command != "list" && target is null))
        {
            var file = options.GetValueOrDefault("--file");
            if (file is not null && target is not null)
            {
                return Error(manifestCommand ? "Pass either a folder or --file FILE." : "Pass either a stack name or --file FILE.", json);
            }
            file ??= Discover(target ?? ".");
            if (file is null)
            {
                return Error(manifestCommand
                    ? "No terrascale.toml or Compose manifest found. Pass a folder or --file FILE."
                    : "No terrascale.toml or Compose manifest found. Provide --file FILE or a stack name.", json);
            }
            (LoadedStack? Loaded, string? Issue) parsed = await StackManifest.ReadAsync(file, ct) switch
            {
                LoadedStack value => (value, StackRules.Check(value.Spec, false)),
                HostingError failure => ((LoadedStack?)null, failure.Message),
            };
            if (parsed.Issue is { } issue)
            {
                return Error(issue, json);
            }
            directory = Path.GetDirectoryName(Path.GetFullPath(file))!;
            manifest = parsed.Loaded!.Spec;
            build = parsed.Loaded.Build;
            target = manifest.Name;
            if (command == "validate")
            {
                return Describe(manifest, json);
            }
            if (command is "dev" or "build")
            {
                return await StackDev.RunAsync(manifest, build, directory, command == "build", options, ct);
            }
        }

        if (command != "list" && !StackRules.ValidName(target))
        {
            return Error("Check the stack name.", json);
        }

        (CliConnection? Value, string? Issue) connection = await CliProfile.ResolveAsync(ct) switch
        {
            CliConnection value => (value, (string?)null),
            HostingError problem => ((CliConnection?)null, problem.Message),
        };
        if (connection.Issue is { } profileIssue)
        {
            return Error(profileIssue, json);
        }
        var origin = connection.Value!.Endpoint;
        var project = connection.Value.ProjectId;
        var token = connection.Value.ApiKey;

        using var client = new TerraScaleClient(origin, token);
        var remote = client.Stacks;
        var wait = options.ContainsKey("--wait");
        var name = target ?? "";
        if (command == "deploy")
        {
            if (options.TryGetValue("--publish", out var repository))
            {
                var publication = await StackDev.PublishAsync(manifest!, build, directory!, repository, options.GetValueOrDefault("--platform"), json, ct);
                (Manifest? Published, string? Failure) result = publication switch
                {
                    Manifest value => (value, null),
                    HostingError error => ((Manifest?)null, error.Message),
                };
                if (result.Failure is { } issue)
                {
                    return Error(issue, json);
                }
                manifest = result.Published;
            }

            var request = new DeployStackRequest(ToSdk(manifest!), expected, createOnly);
            return await remote.DeployAsync(project, name, request, ct) switch
            {
                StackInfo stack => await ShowAsync(remote, stack, wait, json, ct),
                ApiFailure error => Error(FormatError(error, command), json),
            };
        }
        if (command == "rollback")
        {
            return await remote.RollbackAsync(project, name, new RollbackStackRequest(version, expected), ct) switch
            {
                StackInfo stack => await ShowAsync(remote, stack, wait, json, ct),
                ApiFailure error => Error(FormatError(error, command), json),
            };
        }
        if (command == "list")
        {
            return await remote.ListAsync(project, ct) switch
            {
                StackList list => List(list, json),
                ApiFailure error => Error(FormatError(error, command), json),
            };
        }
        if (command == "delete")
        {
            return await remote.DeleteAsync(project, name, ct) switch
            {
                DeletedResponse deleted => await DeletedAsync(remote, project, deleted, wait, json, ct),
                ApiFailure error => Error(FormatError(error, command), json),
            };
        }

        return await remote.GetAsync(project, name, ct) switch
        {
            StackInfo stack => Show(stack, json),
            ApiFailure error => Error(FormatError(error, command), json),
        };
    }

    private static StackSpec ToSdk(Manifest manifest) => new(
        manifest.Name,
        manifest.Regions,
        [.. manifest.Services.Select(s => new StackService(s.Name, s.Image, s.Port, s.ReadyPath, s.Command,
            s.Environment, s.Secrets, s.DependsOn, s.Volumes, s.CpuMilli, s.MemoryMiB, s.User))],
        manifest.Replicas);

    private static async Task<int> DeletedAsync(StacksClient remote, string project, DeletedResponse deleted, bool wait, bool json, CancellationToken ct)
    {
        if (wait)
        {
            if (!json)
            {
                Console.WriteLine($"Waiting for {deleted.Id} to stop…");
            }
            var time = TimeProvider.System;
            var start = time.GetTimestamp();
            while (true)
            {
                var result = await remote.GetAsync(project, deleted.Id, ct);
                if (result is ApiFailure { StatusCode: 404, Code: "stack_not_found" })
                {
                    break;
                }
                var status = Poll(result);
                if (status.Failure is { } failure)
                {
                    if (!failure.IsRetryable || time.GetElapsedTime(start) > TimeSpan.FromMinutes(5))
                    {
                        return Error(FormatError(failure, "status"), json);
                    }
                    await Task.Delay(TimeSpan.FromSeconds(1), time, ct);
                    continue;
                }
                if (status.Next?.Status != "stopping")
                {
                    return Error("The stack name has been reused. Check ts stack status.", json);
                }
                if (time.GetElapsedTime(start) > TimeSpan.FromMinutes(5))
                {
                    return Error("Shutdown is still pending. Check ts stack status.", json);
                }
                await Task.Delay(TimeSpan.FromSeconds(1), time, ct);
            }
        }

        var message = wait ? $"Stopped {deleted.Id}." : $"Shutdown requested for {deleted.Id}.";
        return Write(json ? Encode(deleted) : $"{message} Named volumes are retained.");
    }

    private static async Task<int> ShowAsync(StacksClient remote, StackInfo stack, bool wait, bool json, CancellationToken ct)
    {
        if (!wait)
        {
            return Show(stack, json);
        }

        var time = TimeProvider.System;
        var start = time.GetTimestamp();
        var version = stack.Version;
        if (!json && stack.Status is "deploying" or "degraded")
        {
            Console.WriteLine($"Waiting for {stack.Name} in {string.Join(", ", stack.Regions.Select(r => r.Region))}…");
        }

        while (stack.Status is "deploying" or "degraded")
        {
            if (time.GetElapsedTime(start) > TimeSpan.FromMinutes(5))
            {
                return Error("Deployment is still pending. Check ts stack status.", json);
            }
            await Task.Delay(TimeSpan.FromSeconds(1), time, ct);
            var result = Poll(await remote.GetAsync(stack.ProjectId, stack.Name, ct));
            if (result.Failure is { } failure)
            {
                if (failure.IsRetryable && time.GetElapsedTime(start) <= TimeSpan.FromMinutes(5))
                {
                    continue;
                }
                return Error(FormatError(failure, "status"), json);
            }
            stack = result.Next!;
            if (stack.Version != version)
            {
                return Error("Another deployment replaced this version.", json);
            }
        }

        Show(stack, json);
        return stack.Status == "ready" && stack.ActiveVersion == version ? 0 : 1;
    }

    private static (StackInfo? Next, ApiFailure? Failure) Poll(GetStackOutcome outcome) =>
        outcome switch
        {
            StackInfo stack => (stack, null),
            ApiFailure failure => (null, failure),
        };

    private static string FormatError(ApiFailure failure, string command)
    {
        var message = failure switch
        {
            ValidationFailed { Code: "invalid_stack", Message: { Length: > 0 } detail } => detail,
            ValidationFailed when command == "deploy" => "Deploy rejected. Check the manifest, stack name and expected version.",
            ValidationFailed when command == "rollback" => "Rollback rejected. Run ts stack status to check available versions.",
            ValidationFailed => "Invalid request. Check the project ID and stack name.",
            Unauthorized => "Authentication failed. Check your token.",
            Forbidden => "Access denied. Check your project permissions and token scope.",
            PlanLimitExceeded => "Plan limit reached. Check your project limits.",
            NotFound when command == "rollback" => "Stack or release not found. Run ts stack status to check available versions.",
            NotFound => "Project or stack not found. Check the project ID and stack name.",
            Conflict { Code: "stack_stopping" } => "The stack is stopping. Wait for shutdown to complete before deploying again.",
            Conflict { Code: "stack_capacity", Message: { Length: > 0 } detail } => detail,
            Conflict { Code: "stack_capacity" } => "Insufficient region capacity for this deployment. Check CPU, memory and replicas.",
            Conflict => "The stack changed. Run ts stack status and check the active version before retrying.",
            PayloadTooLarge => "Stack manifest exceeds the maximum request size.",
            RateLimited => "Rate limit reached. Wait before retrying.",
            ServiceUnavailable { Code: "hosting_disabled" } => "Stack hosting is disabled. Check the endpoint or contact the server admin.",
            ServiceUnavailable => "Stack hosting is unavailable. Try again later.",
            ServerFailure => "Server error. Try again later.",
            UnexpectedResponse => "Unexpected response. Check the TerraScale API endpoint.",
            TransportFailure => "Connection failed. Check the endpoint and network.",
            RequestTimedOut => "Request timed out. Check the connection.",
        };

        if (failure.OutcomeUnknown && failure.Code != "hosting_disabled" && command is "deploy" or "rollback" or "delete")
        {
            return "The change may have succeeded. Run ts stack status before retrying.";
        }
        return message;
    }

    private static int Describe(Manifest spec, bool json)
    {
        var services = spec.Services.Select(s => new { s.Name, s.Port, s.DependsOn, s.Volumes, s.CpuMilli, s.MemoryMiB }).ToArray();
        var pinned = StackRules.Check(spec, true) is null;
        var version = StackRules.Prepare(spec).Version;
        if (json)
        {
            return Write(Encode(new { spec.Name, spec.Regions, spec.Replicas, services, pinned, version }));
        }
        Console.WriteLine($"{spec.Name} · {spec.Replicas} per region · {string.Join(", ", spec.Regions)}");
        foreach (var service in services)
        {
            Console.WriteLine($"  {service.Name}  {(service.Port is { } port ? $"HTTP {port}" : "private")}  {service.CpuMilli}m  {service.MemoryMiB} MiB");
        }
        Console.WriteLine($"Version {version}");
        if (!pinned)
        {
            Console.WriteLine("Production requires immutable image digests. Tags work in local development.");
        }

        return 0;
    }

    private static int List(StackList list, bool json)
    {
        if (json)
        {
            return Write(Encode(list));
        }
        foreach (var item in list.Items)
        {
            Console.WriteLine($"{item.Name}  {item.Status}  {item.Url}");
        }
        return list.Items.Count > 0 ? 0 : Write("No stacks deployed.");
    }

    private static int Show(StackInfo stack, bool json)
    {
        if (json)
        {
            return Write(Encode(stack));
        }
        Console.WriteLine($"{stack.Name}  {stack.Status}  {stack.Url}");
        foreach (var url in stack.Aliases ?? [])
        {
            Console.WriteLine($"Alias      {url}");
        }
        Console.WriteLine($"Requested  {stack.Version}");
        Console.WriteLine($"Active     {stack.ActiveVersion ?? "none"}");
        foreach (var region in stack.Regions)
        {
            Console.WriteLine(stack.Status == "stopping" ? $"{region.Region}  {region.Desired} awaiting shutdown"
                : $"{region.Region}  {region.Ready}/{region.Desired} ready  {region.Status}");
        }
        foreach (var release in stack.Releases)
        {
            Console.WriteLine($"{release.CreatedAt:u}  {release.Version}  {string.Join(", ", release.Services)}");
        }
        if (stack.Error is not null)
        {
            Console.Error.WriteLine(stack.Error);
        }
        return 0;
    }

    private static string Encode<T>(T value) => JsonSerializer.Serialize(value, HostingJson.Options);

    private static int Write(string message)
    {
        Console.WriteLine(message);
        return 0;
    }

    private static int Error(string message, bool json) => Program.Error(json ? Encode(new { error = message }) : message);
}
