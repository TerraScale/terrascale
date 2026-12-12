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
using TerraScale.Hosting;

namespace TerraScale.Cli;

internal static class StackDev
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
        "DOCKER_CONTEXT", "DOCKER_HOST", "DOCKER_CONFIG", "DOCKER_TLS_VERIFY", "DOCKER_CERT_PATH", "BUILDX_BUILDER",
        "SSL_CERT_FILE", "SSL_CERT_DIR", "REGISTRY_AUTH_FILE", "CONTAINERS_REGISTRIES_CONF",
    ];

    public static async Task<int> RunAsync(StackSpec spec, string directory, bool buildOnly,
        Dictionary<string, string> options, CancellationToken ct)
    {
        var web = spec.Services.Single(service => service.Port is not null);
        var local = web.Image == $"localhost/{spec.Name}:dev" && File.Exists(Path.Combine(directory, "Dockerfile"));
        if (buildOnly && !local)
        {
            return Program.Error($"Use Dockerfile and image localhost/{spec.Name}:dev to build the web service. Build other images separately.");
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
        var secrets = options.GetValueOrDefault("--secrets-file");
        if (secrets is not null && !Path.GetRelativePath(directory, Path.GetFullPath(secrets)).StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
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
        var file = buildOnly ? "" : await RenderAsync(spec, secrets, targetPort, token);
        if (file is null)
        {
            return Program.Error("Supply --secrets-file FILE with a private JSON map containing every required secret alias. On Unix set mode 0600.");
        }
        try
        {
            if (local && !options.ContainsKey("--no-build"))
            {
                Console.WriteLine($"Building {web.Image}…");
                if (!await DockerAsync(directory, null, ["buildx", "build", "--load", "--tag", web.Image, "."], token))
                {
                    return Program.Error("Build failed. Check the Dockerfile and Docker Buildx.");
                }
            }
            return buildOnly ? 0 : await ServeAsync(directory, spec, project, file, targetPort, probe, options.ContainsKey("--ready-url"), token);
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

    private static async Task<int> ServeAsync(string directory, StackSpec spec, string project, string file, int port, Uri probe, bool custom, CancellationToken ct)
    {
        string[] compose = ["compose", "--project-name", project, "--file", "-"];
        Console.WriteLine($"Starting {spec.Name} with {spec.Services.Count} service(s) in {spec.Regions[0]}…");
        try
        {
            if (!await DockerAsync(directory, file, [.. compose, "up", "--detach", "--no-build", "--remove-orphans",
                "--pull", "missing", "--wait", "--wait-timeout", "120"], ct))
            {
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
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            try
            {
                if (!await DockerAsync(directory, file, [.. compose, "down", "--remove-orphans", "--timeout", "20"], timeout.Token))
                {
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

    private static async Task<bool> DockerAsync(string directory, string? input, string[] args, CancellationToken ct)
    {
        var start = new ProcessStartInfo("docker")
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardInput = input is not null,
            RedirectStandardError = input is not null,
            RedirectStandardOutput = input is not null,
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
            return false;
        }
        try
        {
            if (input is not null)
            {
                var output = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, ct);
                var error = process.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
                await process.StandardInput.WriteAsync(input.AsMemory(), ct);
                process.StandardInput.Close();
                await Task.WhenAll(output, error);
            }
            await process.WaitForExitAsync(ct);
            return process.ExitCode == 0;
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

    private static async Task<string?> RenderAsync(StackSpec spec, string? path, int port, CancellationToken ct)
    {
        var aliases = path is null ? Empty : await LoadAsync(path, ct);
        if (aliases is null)
        {
            return null;
        }
        var services = new Dictionary<string, object>(StringComparer.Ordinal);
        var volumes = new Dictionary<string, object>(StringComparer.Ordinal);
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
        return JsonSerializer.Serialize(new { services, volumes, networks = new { @default = new { @internal = true } } }, ComposeOptions);
    }

    private static string Escape(string value) => value.Replace("$", "$$", StringComparison.Ordinal);

    private static async Task<Dictionary<string, string>?> LoadAsync(string path, CancellationToken ct)
    {
        try
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
            if (file.Length is <= 0 or > 262144 || (!OperatingSystem.IsWindows()
                && (File.GetUnixFileMode(file.SafeFileHandle) & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite)) != 0))
            {
                return null;
            }
            return await JsonSerializer.DeserializeAsync<Dictionary<string, string>>(file, ComposeOptions, ct);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
