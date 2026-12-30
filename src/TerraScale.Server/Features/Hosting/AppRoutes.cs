using System.Collections.Frozen;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting;

internal sealed partial class AppRoutes : BackgroundService
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Binding(string Host, string ProjectId, string App, string Path = "/",
        string? Tenant = null, IReadOnlyList<string>? Reserved = null);

    internal sealed record Mount(AppKey Key, string Prefix);
    private sealed record Snapshot(FrozenDictionary<string, FrozenDictionary<string, Mount>> Hosts);

    private readonly string? _file;
    private readonly string _platform;
    private readonly string _domain;
    private readonly TimeProvider _time;
    private readonly ILogger<AppRoutes> _logger;
    private readonly AppDomainRoutes? _domains;
    private Snapshot _current;
    private DateTime _modified;

    public AppRoutes(string? file, string platform, string domain, TimeProvider time, ILogger<AppRoutes> logger,
        AppDomainRoutes? domains = null)
    {
        _domains = domains;
        _file = string.IsNullOrEmpty(file) ? null : file;
        _platform = platform.TrimEnd('.').ToLowerInvariant();
        _domain = domain;
        _time = time;
        _logger = logger;
        if (_file is null)
        {
            _current = new Snapshot(FrozenDictionary<string, FrozenDictionary<string, Mount>>.Empty);
        }
        else
        {
            _modified = File.GetLastWriteTimeUtc(_file);
            _current = Load(_file);
        }
    }

    internal bool IsPlatform(ReadOnlySpan<char> host) =>
        InZone(host, _platform)
        || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || IPAddress.TryParse(host.Length >= 2 && host[0] == '[' && host[^1] == ']' ? host[1..^1] : host, out _);

    internal Mount? Resolve(string host, string path, out bool knownHost)
    {
        var mount = Match(Volatile.Read(ref _current).Hosts, host, path, out knownHost);
        return knownHost || _domains is null ? mount : _domains.Resolve(host, path, out knownHost);
    }

    internal bool OperatorManages(string host)
    {
        var hosts = Volatile.Read(ref _current).Hosts;
        var dot = host.IndexOf('.');
        if (hosts.ContainsKey(host) || dot > 0 && hosts.ContainsKey("*" + host[dot..]))
        {
            return true;
        }

        if (host.StartsWith("*.", StringComparison.Ordinal))
        {
            foreach (var candidate in hosts.Keys)
            {
                var separator = candidate.IndexOf('.');
                if (separator > 0 && candidate.AsSpan(separator).SequenceEqual(host.AsSpan(1)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    internal bool IsReservedZone(string zone) =>
        InZone(zone, "localhost") || InZone(zone, _platform) || InZone(_platform, zone)
        || InZone(zone, _domain) || InZone(_domain, zone);

    internal static Mount? Match(FrozenDictionary<string, FrozenDictionary<string, Mount>> hosts, string host, string path, out bool knownHost)
    {
        var dot = host.IndexOf('.');
        if (!hosts.TryGetValue(host, out var paths)
            && (dot <= 0 || !hosts.TryGetValue("*" + host[dot..], out paths) || !AppOrigins.IsValidDomain(host)))
        {
            knownHost = false;
            return null;
        }

        knownHost = true;
        var lookup = paths.GetAlternateLookup<ReadOnlySpan<char>>();
        var prefix = path.AsSpan();
        while (!prefix.IsEmpty)
        {
            if (lookup.TryGetValue(prefix, out var mount))
            {
                return mount;
            }
            var slash = prefix.LastIndexOf('/');
            if (slash <= 0)
            {
                break;
            }
            prefix = prefix[..slash];
        }
        return paths.GetValueOrDefault("");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_file is not { } file)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), _time);
        var failed = false;
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var modified = File.GetLastWriteTimeUtc(file);
                if (modified == _modified && !failed)
                {
                    continue;
                }
                var snapshot = Load(file);
                Volatile.Write(ref _current, snapshot);
                _modified = modified;
                failed = false;
                LogReloaded(_logger, snapshot.Hosts.Count);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                if (!failed)
                {
                    LogRejected(_logger, e);
                }
                failed = true;
            }
        }
    }

    private Snapshot Load(string file)
    {
        using var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length > 32 * 1024 * 1024)
        {
            throw new InvalidDataException("The hosted application route file exceeds 32 MiB.");
        }
        var bindings = JsonSerializer.Deserialize<Binding[]>(stream, HostingJson.Options)
            ?? throw new InvalidDataException("Use an array of routes in TS_APP_ROUTES_FILE.");
        var hosts = new Dictionary<string, Dictionary<string, Mount>>(StringComparer.Ordinal);
        foreach (var binding in bindings)
        {
            if (binding is not { Host.Length: > 0 } || !AppOrigins.IsValidName(binding.App)
                || !AppOrigins.IsValidProjectId(binding.ProjectId) || !ValidPath(binding.Path))
            {
                throw new InvalidDataException("Invalid host, app, project ID or mount path in TS_APP_ROUTES_FILE.");
            }
            var host = binding.Host.ToLowerInvariant();
            var zone = host.StartsWith("*.", StringComparison.Ordinal) ? host[2..] : host;
            if (!AppOrigins.IsValidDomain(zone) || zone.EndsWith('.')
                || IsReservedZone(zone) && !AppPlatformHosts.Allows(host, binding.ProjectId, _platform))
            {
                throw new InvalidDataException("Use a separate DNS domain for hosted application routes.");
            }
            if (!hosts.TryGetValue(host, out var paths))
            {
                paths = new Dictionary<string, Mount>(StringComparer.Ordinal);
                hosts.Add(host, paths);
            }
            var prefix = binding.Path == "/" ? "" : binding.Path;
            var key = new AppKey(binding.ProjectId.ToUpperInvariant(), binding.App);
            if (paths.Count != 0 && paths.Values.First().Key.ProjectId != key.ProjectId
                || !paths.TryAdd(prefix, new Mount(key, prefix)))
            {
                throw new InvalidDataException("Use one project per host and a unique path for each application route.");
            }
        }
        return new Snapshot(hosts.ToFrozenDictionary(static entry => entry.Key,
            static entry => entry.Value.ToFrozenDictionary(StringComparer.Ordinal), StringComparer.Ordinal));
    }

    private static bool ValidPath(string? path)
    {
        if (path == "/")
        {
            return true;
        }
        return path is { Length: >= 2 and <= 1024 } && path[0] == '/'
            && path[1..].Split('/').All(static part => part.Length > 0 && part[0] != '_'
                && part.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));
    }

    private static bool InZone(ReadOnlySpan<char> host, string zone) =>
        host.Equals(zone, StringComparison.OrdinalIgnoreCase)
        || (host.Length > zone.Length
            && host[host.Length - zone.Length - 1] == '.'
            && host.EndsWith(zone, StringComparison.OrdinalIgnoreCase));

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to refresh hosted application routes. Keeping the previous configuration.")]
    private static partial void LogRejected(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Refreshed hosted application routes for {HostCount} host patterns.")]
    private static partial void LogReloaded(ILogger logger, int hostCount);
}
