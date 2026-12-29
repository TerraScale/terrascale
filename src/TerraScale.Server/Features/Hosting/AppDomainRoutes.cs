using System.Collections.Frozen;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Hosting;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting;

internal sealed partial class AppDomainRoutes(AppDomainStore store, DocumentEngine engine, HostingDatabase database, TimeProvider time, ILogger<AppDomainRoutes> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private sealed record Snapshot(
        FrozenDictionary<string, FrozenDictionary<string, AppRoutes.Mount>> Hosts,
        FrozenDictionary<string, FrozenDictionary<string, string>> Tenants);

    private Snapshot _snapshot = new(
        FrozenDictionary<string, FrozenDictionary<string, AppRoutes.Mount>>.Empty,
        FrozenDictionary<string, FrozenDictionary<string, string>>.Empty);

    internal AppRoutes.Mount? Resolve(string host, string path, out bool knownHost) =>
        AppRoutes.Match(Volatile.Read(ref _snapshot).Hosts, host, path, out knownHost);

    internal string? ResolveTenantId(string host, string path)
    {
        var snapshot = Volatile.Read(ref _snapshot);
        var dot = host.IndexOf('.');
        string matchedHost;
        FrozenDictionary<string, AppRoutes.Mount>? hostPaths;
        if (snapshot.Hosts.TryGetValue(host, out hostPaths))
        {
            matchedHost = host;
        }
        else if (dot > 0 && snapshot.Hosts.TryGetValue("*" + host[dot..], out hostPaths) && AppOrigins.IsValidDomain(host))
        {
            matchedHost = "*" + host[dot..];
        }
        else
        {
            return null;
        }

        if (!snapshot.Tenants.TryGetValue(matchedHost, out var tenantPaths))
        {
            return null;
        }

        var lookup = hostPaths.GetAlternateLookup<ReadOnlySpan<char>>();
        var prefix = path.AsSpan();
        while (!prefix.IsEmpty)
        {
            if (lookup.TryGetValue(prefix, out var mount))
            {
                return tenantPaths.GetValueOrDefault(mount.Prefix);
            }
            var slash = prefix.LastIndexOf('/');
            if (slash <= 0)
            {
                break;
            }
            prefix = prefix[..slash];
        }
        return hostPaths.ContainsKey("") ? tenantPaths.GetValueOrDefault("") : null;
    }

    internal async ValueTask<bool> RefreshAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (await store.ListAllAsync(cancellationToken) is not AppDomainSet set)
            {
                return false;
            }
            Volatile.Write(ref _snapshot, BuildSnapshot(set));
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var changed = 1;
        void Changed(CommittedOpBatch batch)
        {
            if (batch.DatabaseKey == database.DatabaseKey
                && batch.Entries.Any(static entry => entry.Collection is AppDomainStore.Routes or AppDomainStore.Claims || (entry.Collection == SystemStore.ProjectsCol && entry.Kind == OpLogKinds.DocumentDelete)))
            {
                Interlocked.Exchange(ref changed, 1);
            }
        }
        using var local = engine.AddLocalCommitListener(Changed);
        using var remote = engine.AddRemoteApplyListener(Changed);
        using var restored = engine.AddDatabaseRestoredListener(change =>
        {
            if (change.DatabaseKey == database.DatabaseKey)
            {
                Interlocked.Exchange(ref changed, 1);
            }
        });
        var nextScan = time.GetUtcNow();
        var failed = false;
        using var timer = new PeriodicTimer(Interval, time);
        do
        {
            if (Interlocked.Exchange(ref changed, 0) == 0 && !failed && time.GetUtcNow() < nextScan)
            {
                continue;
            }
            var loaded = await RefreshAsync(stoppingToken);
            nextScan = time.GetUtcNow().AddMinutes(5);
            if (!loaded && !failed)
            {
                LogRejected(logger);
            }
            failed = !loaded;
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal static FrozenDictionary<string, FrozenDictionary<string, AppRoutes.Mount>> Build(AppDomainSet set) =>
        BuildSnapshot(set).Hosts;

    private static Snapshot BuildSnapshot(AppDomainSet set)
    {
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var claim in set.Claims)
        {
            if (AppDomainRules.NormalizeHost(claim.Host, out _) == claim.Host)
            {
                owners[claim.Host] = claim.ProjectId;
            }
        }
        var hosts = new Dictionary<string, Dictionary<string, AppRoutes.Mount>>(StringComparer.Ordinal);
        var tenants = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var record in set.Records)
        {
            if (!owners.TryGetValue(record.Host, out var owner) || owner != record.ProjectId
                || AppDomainRules.NormalizePath(record.Path) != record.Path)
            {
                continue;
            }
            if (!hosts.TryGetValue(record.Host, out var paths))
            {
                paths = new Dictionary<string, AppRoutes.Mount>(StringComparer.Ordinal);
                hosts.Add(record.Host, paths);
            }
            var prefix = record.Path == "/" ? "" : record.Path;
            paths.TryAdd(prefix, new AppRoutes.Mount(new AppKey(record.ProjectId.ToUpperInvariant(), record.App), prefix));
            if (!string.IsNullOrWhiteSpace(record.TenantId))
            {
                if (!tenants.TryGetValue(record.Host, out var tenantPaths))
                {
                    tenantPaths = new Dictionary<string, string>(StringComparer.Ordinal);
                    tenants.Add(record.Host, tenantPaths);
                }
                tenantPaths.TryAdd(prefix, record.TenantId);
            }
        }
        return new Snapshot(
            hosts.ToFrozenDictionary(static entry => entry.Key,
                static entry => entry.Value.ToFrozenDictionary(StringComparer.Ordinal), StringComparer.Ordinal),
            tenants.ToFrozenDictionary(static entry => entry.Key,
                static entry => entry.Value.ToFrozenDictionary(StringComparer.Ordinal), StringComparer.Ordinal));
    }

    public override void Dispose()
    {
        _gate.Dispose();
        base.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to refresh project app domains. Keeping the previous routes.")]
    private static partial void LogRejected(ILogger logger);
}
