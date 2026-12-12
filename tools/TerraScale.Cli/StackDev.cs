using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using TerraScale.Hosting;

namespace TerraScale.Cli;

internal static partial class StackDev
{
    private static readonly JsonSerializerOptions ComposeOptions = new(HostingJson.Options)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        AllowDuplicateProperties = false,
    };
    private static readonly Dictionary<string, string> Empty = new(StringComparer.Ordinal);
    private static readonly string[] Tmp = ["/tmp:rw,nosuid,nodev,mode=1777,size=128m"];
    private static readonly string[] Drop = ["ALL"];
    private static readonly string[] Policies = ["no-new-privileges:true"];
    private static readonly string[] ContainerEnvironment =
    [
        "PATH", "HOME", "USERPROFILE", "SystemRoot", "TEMP", "TMPDIR", "TMP", "XDG_RUNTIME_DIR",
        "DOCKER_CONTEXT", "DOCKER_HOST", "DOCKER_CONFIG", "DOCKER_TLS_VERIFY", "DOCKER_CERT_PATH", "BUILDX_BUILDER", "BUILDX_CONFIG",
        "SSL_CERT_FILE", "SSL_CERT_DIR", "REGISTRY_AUTH_FILE", "CONTAINERS_REGISTRIES_CONF",
    ];

    private readonly record struct ResolvedBuild(string Context, string Dockerfile);

    private readonly record struct DockerResult(bool Succeeded, string? Diagnostic);

    private sealed record ComposePlan(string Json, string[] Secrets);

    public static async Task<int> RunAsync(StackSpec spec, StackBuild? build, string directory, bool buildOnly,
        Dictionary<string, string> options, CancellationToken ct)
    {
        var web = spec.Services.Single(service => service.Port is not null);
        var wantsLocalBuild = build is not null || web.Image == $"localhost/{spec.Name}:dev";
        if (buildOnly && !wantsLocalBuild)
        {
            return Program.Error($"Use build or Dockerfile with image localhost/{spec.Name}:dev to build the web service. Build other images separately.");
        }
        var shouldBuild = wantsLocalBuild && (buildOnly || !options.ContainsKey("--no-build"));
        ResolvedBuild resolvedBuild = default;
        if (shouldBuild && !TryResolveBuild(directory, build, publish: false, out resolvedBuild, out var buildError))
        {
            return Program.Error(buildError!);
        }
        if (!int.TryParse(options.GetValueOrDefault("--port", "5080"), NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            || port is < 1 or > 65535)
        {
            return Program.Error("Choose a local port between 1 and 65535.");
        }
        var https = options.ContainsKey("--https");
        var scheme = https ? Uri.UriSchemeHttps : Uri.UriSchemeHttp;
        var url = options.GetValueOrDefault("--ready-url", $"{scheme}://localhost:{port}{web.ReadyPath ?? "/"}");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var probe) || probe.Scheme != scheme
            || probe.Port != port || !StackHttps.Allowed(probe.Host) || probe.UserInfo.Length != 0
            || probe.Query.Length != 0 || probe.Fragment.Length != 0 || probe.AbsolutePath.StartsWith("//", StringComparison.Ordinal))
        {
            return Program.Error("Use a local readiness URL on the chosen port and scheme, for example https://web.dev.localhost:5080/ready.");
        }
        if (https && !buildOnly && StackHttps.CheckPort(port) is { } portError)
        {
            return Program.Error(portError);
        }
        var secrets = options.GetValueOrDefault("--secrets-file");
        if (secrets is not null && !SecretsOutside(directory, secrets))
        {
            return Program.Error("Keep the secret file outside the build directory.");
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var signal = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            lifetime.Cancel();
        });
        var token = lifetime.Token;
        var project = "ts-dev-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(directory + "/" + spec.Name)).AsSpan(0, 12));
        using var gate = Acquire(directory, project);
        if (gate is null)
        {
            return Program.Error("This Stack is in use or the local development directory is not writable.");
        }
        var targetPort = https ? LocalPort(port) : port;
        var plan = buildOnly ? new ComposePlan("", []) : await RenderAsync(spec, secrets, targetPort, token);
        if (plan is null)
        {
            return Program.Error("Supply --secrets-file FILE with a private JSON map containing every required secret alias. On Unix set mode 0600.");
        }
        try
        {
            if (shouldBuild)
            {
                Console.WriteLine($"Building {web.Image}…");
                var built = await DockerAsync(directory, null,
                    ["buildx", "build", "--load", "--file", resolvedBuild.Dockerfile, "--tag", web.Image, resolvedBuild.Context], token);
                if (!built.Succeeded)
                {
                    if (built.Diagnostic is { } detail)
                    {
                        Console.Error.WriteLine(detail);
                    }
                    return Program.Error("Build failed. Check the Dockerfile and Docker Buildx.");
                }
            }
            return buildOnly ? 0 : await ServeAsync(directory, spec, project, plan, targetPort, probe, options.ContainsKey("--ready-url"), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return 130;
        }
        catch (Win32Exception)
        {
            return Program.Error("Install Docker with the Compose plugin and check that the daemon is running.");
        }
    }

    private static FileStream? Acquire(string directory, string project)
    {
        try
        {
            var root = Directory.CreateDirectory(Path.Combine(directory, ".terrascale-data"));
            return new FileStream(Path.Combine(root.FullName, project + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static int LocalPort(int excluded)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var bound = ((IPEndPoint)listener.LocalEndpoint).Port;
        if (bound != excluded)
        {
            return bound;
        }
        using var other = new TcpListener(IPAddress.Loopback, 0);
        other.Start();
        return ((IPEndPoint)other.LocalEndpoint).Port;
    }

    private static async Task<int> ServeAsync(string directory, StackSpec spec, string project, ComposePlan plan, int port, Uri probe, bool custom, CancellationToken ct)
    {
        string[] compose = ["compose", "--project-name", project, "--file", "-"];
        Console.WriteLine($"Starting {spec.Name} with {spec.Services.Count} service(s) in {spec.Regions[0]}…");
        try
        {
            var started = await DockerAsync(directory, plan.Json, [.. compose, "up", "--detach", "--no-build", "--remove-orphans",
                "--pull", "missing", "--wait", "--wait-timeout", "120"], ct, redact: plan.Secrets);
            if (!started.Succeeded)
            {
                if (started.Diagnostic is { } detail)
                {
                    Console.Error.WriteLine(detail);
                }
                return Program.Error("Compose failed. Check that the images are available, Docker is running and the port is free.");
            }

            var origin = new Uri($"http://127.0.0.1:{port}");
            var target = new UriBuilder(origin) { Path = probe.AbsolutePath }.Uri;
            var address = custom ? probe : new Uri(probe, "/");
            using var probes = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false })
            {
                Timeout = TimeSpan.FromSeconds(2),
            };
            var time = TimeProvider.System;
            var start = time.GetTimestamp();
            var limit = TimeSpan.FromSeconds(custom ? 300 : 120);
            Console.WriteLine($"Waiting for {probe}…");
            while (!await ReadyAsync(probes, target, probe, ct))
            {
                if (time.GetElapsedTime(start) > limit)
                {
                    return Program.Error($"The web service did not return a successful readiness response within {limit.TotalSeconds} seconds.");
                }
                await Task.Delay(custom ? 1000 : 250, ct);
            }
            if (probe.Scheme == Uri.UriSchemeHttps)
            {
                return await StackHttps.RunAsync(address, origin, project, ct);
            }
            Console.WriteLine($"Ready at {address}  ·  {project}");
            Console.WriteLine("Press Ctrl+C to stop. Named volumes persist.");
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }
        finally
        {
            var persistent = StackRules.Persistent(spec);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(persistent ? 110 : 45));
            try
            {
                var stopped = await DockerAsync(directory, plan.Json, [.. compose, "down", "--remove-orphans", "--timeout", persistent ? "90" : "15"],
                    timeout.Token, redact: plan.Secrets);
                if (!stopped.Succeeded)
                {
                    if (stopped.Diagnostic is { } detail)
                    {
                        Console.Error.WriteLine(detail);
                    }
                    Console.Error.WriteLine($"Check docker compose ls for {project}. Some containers may still be running.");
                }
            }
            catch (Exception error) when (error is IOException or OperationCanceledException)
            {
                Console.Error.WriteLine($"Could not finish stopping {project}. Check docker compose ls.");
            }
        }
    }

    private static async Task<bool> ReadyAsync(HttpClient client, Uri url, Uri probe, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Host = probe.Authority;
            request.Headers.Add("X-Forwarded-Proto", probe.Scheme);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            return response.IsSuccessStatusCode;
        }
        catch (Exception error) when (error is HttpRequestException || error is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private static async Task<DockerResult> DockerAsync(
        string directory, string? input, string[] args, CancellationToken ct,
        bool quiet = false, IReadOnlyCollection<string>? redact = null)
    {
        var redirected = input is not null || quiet;
        var start = new ProcessStartInfo("docker")
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardInput = input is not null,
            RedirectStandardError = redirected,
            RedirectStandardOutput = redirected,
        };
        start.Environment.Clear();
        foreach (var key in ContainerEnvironment)
        {
            if (Environment.GetEnvironmentVariable(key) is { } value)
            {
                start.Environment[key] = value;
            }
        }
        start.Environment["COMPOSE_DISABLE_ENV_FILE"] = "true";
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }
        using var process = new Process { StartInfo = start };
        ct.ThrowIfCancellationRequested();
        if (!process.Start())
        {
            return new DockerResult(false, null);
        }
        try
        {
            string[]? streams = null;
            if (redirected)
            {
                var output = TailAsync(process.StandardOutput, ct);
                var error = TailAsync(process.StandardError, ct);
                if (input is not null)
                {
                    try
                    {
                        await process.StandardInput.WriteAsync(input.AsMemory(), ct);
                    }
                    catch (IOException)
                    {
                    }
                    finally
                    {
                        process.StandardInput.Close();
                    }
                }
                streams = await Task.WhenAll(output, error);
            }
            await process.WaitForExitAsync(ct);
            if (process.ExitCode == 0)
            {
                return new DockerResult(true, null);
            }
            var raw = streams is null ? null
                : !string.IsNullOrWhiteSpace(streams[1]) ? streams[1] : streams[0];
            return new DockerResult(false, SanitizeDiagnostic(raw, redact, 4096));
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    private static async Task<string> TailAsync(StreamReader reader, CancellationToken ct)
    {
        const int Limit = 8192;
        var ring = new char[Limit];
        var chunk = new char[1024];
        var total = 0L;
        var pos = 0;
        while (await reader.ReadAsync(chunk.AsMemory(), ct) is var read and > 0)
        {
            if (read >= Limit)
            {
                chunk.AsSpan(read - Limit, Limit).CopyTo(ring);
                pos = 0;
            }
            else
            {
                var first = Math.Min(read, Limit - pos);
                chunk.AsSpan(0, first).CopyTo(ring.AsSpan(pos));
                if (first < read)
                {
                    chunk.AsSpan(first, read - first).CopyTo(ring);
                }
                pos = (pos + read) % Limit;
            }
            total += read;
        }
        if (total == 0)
        {
            return "";
        }
        if (total <= Limit)
        {
            return new string(ring, 0, (int)total);
        }
        var result = new char[Limit];
        var tail = Limit - pos;
        ring.AsSpan(pos, tail).CopyTo(result);
        ring.AsSpan(0, pos).CopyTo(result.AsSpan(tail));
        return new string(result);
    }

    private static string? SanitizeDiagnostic(string? raw, IReadOnlyCollection<string>? redact, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }
        var cleaned = StripControlChars(raw);
        if (redact is { Count: > 0 })
        {
            foreach (var secret in redact.Where(static s => s.Length > 0).OrderByDescending(static s => s.Length))
            {
                cleaned = cleaned.Replace(secret, "[REDACTED]", StringComparison.Ordinal);
                var escaped = Escape(secret);
                if (escaped != secret)
                {
                    cleaned = cleaned.Replace(escaped, "[REDACTED]", StringComparison.Ordinal);
                }
            }
        }
        cleaned = UrlCredentialsPattern().Replace(cleaned, "://[REDACTED]@");
        cleaned = AuthHeaderPattern().Replace(cleaned, "$1 [REDACTED]");
        cleaned = cleaned.Trim();
        if (cleaned.Length == 0)
        {
            return null;
        }
        return cleaned.Length > maxChars ? cleaned[^maxChars..].TrimStart() : cleaned;
    }

    private static string StripControlChars(string text)
    {
        var builder = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '\x1b' && i + 1 < text.Length && text[i + 1] == '[')
            {
                i += 2;
                while (i < text.Length && text[i] is not (>= '@' and <= '~'))
                {
                    i++;
                }
                continue;
            }
            if (ch == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }
                builder.Append('\n');
            }
            else if (ch is '\n' or '\t' || (ch >= ' ' && ch != '\x7f'))
            {
                builder.Append(ch);
            }
        }
        return builder.ToString();
    }

    private static bool TryResolveBuild(string directory, StackBuild? configured, bool publish, out ResolvedBuild resolved, out string? error)
    {
        resolved = default;
        var target = configured ?? new StackBuild(".", "Dockerfile");
        var fullRoot = Path.GetFullPath(directory);
        var fullContext = Path.GetFullPath(Path.Combine(fullRoot, target.Context));
        var fullDockerfile = Path.GetFullPath(Path.Combine(fullContext, target.Dockerfile));
        if (!TryResolvePath(fullRoot, out var resolvedRoot)
            || !TryResolvePath(fullContext, out var resolvedContext)
            || !TryResolvePath(fullDockerfile, out var resolvedDockerfile)
            || !IsWithin(fullRoot, fullContext) || !IsWithin(resolvedRoot, resolvedContext)
            || !IsWithin(fullRoot, fullDockerfile) || !IsWithin(resolvedRoot, resolvedDockerfile))
        {
            error = "Build context and Dockerfile must stay inside the project folder.";
            return false;
        }
        if (!Directory.Exists(fullContext))
        {
            error = publish
                ? "--publish requires an existing build context directory inside the project folder."
                : $"Missing build context directory '{target.Context}'. Check the manifest build context.";
            return false;
        }
        if (!File.Exists(fullDockerfile))
        {
            var defaultFile = target.Context == "." && target.Dockerfile == "Dockerfile";
            error = publish
                ? (defaultFile ? "--publish requires a Dockerfile beside the manifest."
                    : $"--publish could not find Dockerfile '{target.Dockerfile}' in build context '{target.Context}'.")
                : (defaultFile ? "Missing Dockerfile beside the manifest. Add a Dockerfile or use --no-build for a prebuilt local image."
                    : $"Missing Dockerfile '{target.Dockerfile}' in build context '{target.Context}'. Add the Dockerfile or use --no-build for a prebuilt local image.");
            return false;
        }
        var contextArg = Path.GetRelativePath(fullRoot, fullContext).Replace('\\', '/');
        var dockerfileArg = Path.GetRelativePath(fullRoot, fullDockerfile).Replace('\\', '/');
        if (contextArg.StartsWith('-') || dockerfileArg.StartsWith('-'))
        {
            error = "Build context and Dockerfile paths cannot start with '-'.";
            return false;
        }
        resolved = new ResolvedBuild(contextArg, dockerfileArg);
        error = null;
        return true;
    }

    private static bool SecretsOutside(string directory, string secrets)
    {
        try
        {
            var fullDir = Path.GetFullPath(directory);
            var fullSecrets = Path.GetFullPath(secrets);
            if (IsWithin(fullDir, fullSecrets))
            {
                return false;
            }
            if (!TryResolvePath(fullDir, out var resolvedDir) || !TryResolvePath(fullSecrets, out var resolvedSecrets))
            {
                return false;
            }
            return !IsWithin(resolvedDir, resolvedSecrets);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool TryResolvePath(string path, out string resolved, int depth = 0)
    {
        var full = Path.GetFullPath(path);
        if (depth >= 8)
        {
            resolved = "";
            return false;
        }
        var root = Path.GetPathRoot(full) ?? "";
        var current = root;
        var remainder = full[root.Length..];
        foreach (var part in remainder.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            FileSystemInfo? target = null;
            try
            {
                if (Directory.Exists(current))
                {
                    target = Directory.ResolveLinkTarget(current, returnFinalTarget: true);
                }
                else if (File.Exists(current) || new FileInfo(current).LinkTarget is not null)
                {
                    target = File.ResolveLinkTarget(current, returnFinalTarget: true);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                resolved = "";
                return false;
            }
            if (target is not null)
            {
                var next = Path.GetFullPath(target.FullName);
                if (!string.Equals(next, current, StringComparison.Ordinal))
                {
                    if (!TryResolvePath(next, out current, depth + 1))
                    {
                        resolved = "";
                        return false;
                    }
                }
            }
        }
        resolved = current;
        return true;
    }

    private static bool IsWithin(string root, string target)
    {
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var relative = Path.GetRelativePath(root, target);
        if (relative == ".")
        {
            return true;
        }
        return !Path.IsPathRooted(relative)
            && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, comparison)
            && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, comparison);
    }

    private static async Task<ComposePlan?> RenderAsync(StackSpec spec, string? path, int port, CancellationToken ct)
    {
        var aliases = path is null ? Empty : await LoadAsync(path, ct);
        if (aliases is null)
        {
            return null;
        }
        var services = new Dictionary<string, object>(StringComparer.Ordinal);
        var volumes = new Dictionary<string, object>(StringComparer.Ordinal);
        List<string> secrets = [];
        foreach (var service in spec.Services)
        {
            var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["TS_REGION"] = spec.Regions[0], ["TS_STACK"] = spec.Name };
            foreach (var (key, value) in service.Environment ?? Empty)
            {
                env.Add(key, Escape(value));
            }
            foreach (var (key, alias) in service.Secrets ?? Empty)
            {
                if (!aliases.TryGetValue(alias, out var value) || value is not { Length: > 0 and <= 16384 } || value.Contains('\0'))
                {
                    return null;
                }
                secrets.Add(value);
                env.Add(key, Escape(value));
            }
            foreach (var mount in service.Volumes ?? [])
            {
                volumes.TryAdd(mount[..mount.IndexOf(':')], new { });
            }
            services.Add(service.Name, new
            {
                service.Image,
                service.User,
                command = service.Command?.Select(Escape),
                environment = env,
                depends_on = service.DependsOn,
                service.Volumes,
                ports = service.Port is int target ? new[] { $"127.0.0.1:{port}:{target}/tcp" } : null,
                cpus = service.CpuMilli / 1000m,
                mem_limit = service.MemoryMiB * 1024L * 1024L,
                pids_limit = 512,
                init = true,
                read_only = true,
                tmpfs = Tmp,
                cap_drop = Drop,
                security_opt = Policies,
            });
        }
        var json = JsonSerializer.Serialize(new { services, volumes, networks = new { @default = new { @internal = true } } }, ComposeOptions);
        return new ComposePlan(json, [.. secrets]);
    }

    private static string Escape(string value) => value.Replace("$", "$$", StringComparison.Ordinal);

    private static async Task<Dictionary<string, string>?> LoadAsync(string path, CancellationToken ct)
    {
        try
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
            if (!file.CanSeek || file.Length is <= 0 or > 262144 || !CliProfile.PrivateAccess(file))
            {
                return null;
            }
            return await JsonSerializer.DeserializeAsync<Dictionary<string, string>>(file, ComposeOptions, ct);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"://[^/\s:@]+:[^/\s@]+@", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex UrlCredentialsPattern();

    [GeneratedRegex(@"\b(Bearer|Basic)\s+[A-Za-z0-9._~+/=-]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex AuthHeaderPattern();
}
