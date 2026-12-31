using System.Collections.Frozen;
using System.Net;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Identity;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Edge;

internal sealed record AppRouteMatch(
    AppKey Key,
    AppKey AuthKey,
    string Host,
    string Mount,
    string Path,
    AppTenant? Tenant,
    bool IsHostOwned,
    string? PreviewVersion = null);

internal readonly record struct AppRoutePlatform;
internal readonly record struct AppRouteNotFound;
internal readonly record struct AppRouteTenantNotFound;
internal readonly record struct AppRouteUnavailable;

internal readonly union AppRouteOutcome(
    AppRouteMatch,
    AppRoutePlatform,
    AppRouteNotFound,
    AppRouteTenantNotFound,
    AppRouteUnavailable);

internal sealed record AppEdgeStaticRoute(
    string Host,
    AppKey Key,
    string Path = "/",
    AppTenantMode Tenant = AppTenantMode.None,
    IReadOnlyList<string>? Reserved = null);

internal sealed partial class AppEdgeRouter : IDisposable
{
    private const long MaxOperatorFileBytes = 32L * 1024 * 1024;
    private static readonly TimeSpan ReloadInterval = TimeSpan.FromSeconds(1);

    private sealed record RouteEntry(
        AppKey Key,
        string Prefix,
        AppTenantMode TenantMode,
        FrozenSet<string> Reserved);

    private sealed record HostTable(
        string ProjectId,
        AppKey AuthKey,
        FrozenDictionary<string, RouteEntry> Paths);

    private sealed record RouteSnapshot(
        FrozenDictionary<string, HostTable> ExactHosts,
        FrozenDictionary<string, HostTable> WildcardHosts);

    private static readonly RouteSnapshot EmptySnapshot = new(
        FrozenDictionary<string, HostTable>.Empty,
        FrozenDictionary<string, HostTable>.Empty);

    private readonly Rollouts.AppReleaseSelector? _previewSelector;
    private readonly AppOrigins _origins;
    private readonly string _platformHost;
    private readonly string? _operatorRoutesFile;
    private readonly IReadOnlyList<AppEdgeStaticRoute>? _staticOperatorRoutes;
    private readonly AppDomainStore? _domainStore;
    private readonly AppReleaseStore? _releaseStore;
    private readonly AppTenants? _tenants;
    private readonly TimeProvider _time;
    private readonly HostingDatabase? _database;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly IDisposable? _localListener;
    private readonly IDisposable? _remoteListener;
    private readonly IDisposable? _restoredListener;

    private RouteSnapshot _snapshot = EmptySnapshot;
    private DateTime _operatorModified;
    private long _nextFileCheck;
    private int _dirty = 1;
    private int _disposed;

    public AppEdgeRouter(
        AppOrigins origins,
        string platformHost,
        TimeProvider time,
        string? operatorRoutesFile = null,
        AppDomainStore? domainStore = null,
        AppReleaseStore? releaseStore = null,
        AppTenants? tenants = null,
        DocumentEngine? engine = null,
        HostingDatabase? database = null,
        IReadOnlyList<AppEdgeStaticRoute>? staticOperatorRoutes = null,
        Rollouts.AppReleaseSelector? previewSelector = null)
    {
        ArgumentNullException.ThrowIfNull(origins);
        ArgumentNullException.ThrowIfNull(time);

        _previewSelector = previewSelector;
        _origins = origins;
        _platformHost = (platformHost ?? string.Empty).Trim().TrimEnd('.').ToLowerInvariant();
        _operatorRoutesFile = string.IsNullOrWhiteSpace(operatorRoutesFile) ? null : operatorRoutesFile;
        _staticOperatorRoutes = staticOperatorRoutes;
        _domainStore = domainStore;
        _releaseStore = releaseStore;
        _tenants = tenants;
        _time = time;
        _database = database;

        if (engine is not null && database is not null)
        {
            _localListener = engine.AddLocalCommitListener(OnCommit);
            _remoteListener = engine.AddRemoteApplyListener(OnCommit);
            _restoredListener = engine.AddDatabaseRestoredListener(OnRestored);
        }

        if (_staticOperatorRoutes is not null && _domainStore is null && _operatorRoutesFile is null)
        {
            _snapshot = BuildSnapshot(_staticOperatorRoutes, null, []);
            _dirty = 0;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _localListener?.Dispose();
        _remoteListener?.Dispose();
        _restoredListener?.Dispose();
        _refreshGate.Dispose();
    }

    internal void Invalidate() => Interlocked.Exchange(ref _dirty, 1);

    internal async ValueTask<bool> RefreshAsync(CancellationToken cancellationToken)
    {
        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await RefreshCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    internal async ValueTask<AppRouteOutcome> ResolveAsync(
        HostString hostString,
        string rawPath,
        CancellationToken cancellationToken)
    {
        await EnsureCurrentAsync(cancellationToken).ConfigureAwait(false);
        if (!TryExtractHost(hostString, out var host, out var isBracketedIp))
        {
            return isBracketedIp ? new AppRoutePlatform() : new AppRouteNotFound();
        }

        return await ResolveNormalizedAsync(host, rawPath, cancellationToken).ConfigureAwait(false);
    }

    internal async ValueTask<AppRouteOutcome> ResolveAsync(
        string host,
        string rawPath,
        CancellationToken cancellationToken)
    {
        await EnsureCurrentAsync(cancellationToken).ConfigureAwait(false);
        return await ResolveNormalizedAsync(NormalizeRawHost(host), rawPath, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<AppRouteOutcome> ResolveNormalizedAsync(
        string? host,
        string rawPath,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(host))
        {
            return new AppRouteNotFound();
        }

        var path = NormalizeRequestPath(rawPath);
        if (path is null)
        {
            return new AppRouteNotFound();
        }

        var snapshot = Volatile.Read(ref _snapshot);

        if (snapshot.ExactHosts.TryGetValue(host, out var exactTable))
        {
            return await MatchExactAsync(exactTable, host, path, cancellationToken).ConfigureAwait(false);
        }

        var dot = host.IndexOf('.');
        if (dot > 0 && AppOrigins.IsValidDomain(host))
        {
            var wildcardKey = "*" + host[dot..];
            if (snapshot.WildcardHosts.TryGetValue(wildcardKey, out var wildcardTable))
            {
                return await MatchWildcardAsync(wildcardTable, host, path, host[..dot], cancellationToken).ConfigureAwait(false);
            }
        }

        if (_origins.Enabled
            && _origins.OwnsSpan(host.AsSpan())
            && !host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            var appKey = _origins.Resolve(host);
            if (appKey is not null)
            {
                return new AppRouteMatch(
                    appKey,
                    appKey,
                    host,
                    string.Empty,
                    path,
                    Tenant: null,
                    IsHostOwned: AppEdgeHeaders.IsHostOwnedPath(path));
            }

            if (AppPreviewAddress.TryParse(_origins, host, out var preview))
            {
                var previewKey = _previewSelector is not null
                    ? (await _previewSelector.ResolvePreviewHostAsync(host, cancellationToken))?.Key
                    : preview.AppName is { } previewApp ? new AppKey(preview.ProjectId, previewApp) : null;
                if (previewKey is null || previewKey.ProjectId != preview.ProjectId)
                {
                    return new AppRouteNotFound();
                }
                return new AppRouteMatch(
                    previewKey,
                    previewKey,
                    host,
                    string.Empty,
                    path,
                    Tenant: null,
                    IsHostOwned: AppEdgeHeaders.IsHostOwnedPath(path),
                    PreviewVersion: preview.ShortVersion);
            }

            return new AppRouteNotFound();
        }

        return IsPlatformHost(host.AsSpan()) ? new AppRoutePlatform() : new AppRouteNotFound();
    }

    private async ValueTask<AppRouteOutcome> MatchExactAsync(
        HostTable table,
        string host,
        string path,
        CancellationToken cancellationToken)
    {
        AppKey key;
        string mount;
        string remainder;
        bool isHostOwned;

        if (TryMatchPrefix(table.Paths, path, out var entry, out var matchedRemainder))
        {
            key = entry.Key;
            mount = entry.Prefix;
            remainder = matchedRemainder;
            isHostOwned = AppEdgeHeaders.IsHostOwnedPath(remainder);
        }
        else if (AppEdgeHeaders.IsHostOwnedPath(path))
        {
            key = table.AuthKey;
            mount = string.Empty;
            remainder = path;
            isHostOwned = true;
        }
        else
        {
            return new AppRouteNotFound();
        }

        var domainTenant = await ResolveDomainTenantAsync(table.ProjectId, host, path, cancellationToken).ConfigureAwait(false);
        return domainTenant switch
        {
            OptionalTenantFound found => new AppRouteMatch(key, table.AuthKey, host, mount, remainder, found.Tenant, isHostOwned),
            AppRouteTenantNotFound missing => missing,
            AppRouteNotFound notFound => notFound,
            AppRouteUnavailable unavailable => unavailable,
        };
    }

    private async ValueTask<AppRouteOutcome> MatchWildcardAsync(
        HostTable table,
        string host,
        string path,
        string label,
        CancellationToken cancellationToken)
    {
        if (!TryMatchPrefix(table.Paths, path, out var entry, out var remainder))
        {
            if (!AppEdgeHeaders.IsHostOwnedPath(path))
            {
                return new AppRouteNotFound();
            }

            var hostOwnedTenant = await ResolveWildcardHostOwnedTenantAsync(table, label, cancellationToken).ConfigureAwait(false);
            return hostOwnedTenant switch
            {
                OptionalTenantFound found => new AppRouteMatch(table.AuthKey, table.AuthKey, host, string.Empty, path, found.Tenant, IsHostOwned: true),
                AppRouteTenantNotFound missing => missing,
                AppRouteNotFound notFound => notFound,
                AppRouteUnavailable unavailable => unavailable,
            };
        }

        if (entry.Reserved.Contains(label))
        {
            return new AppRouteNotFound();
        }

        if (entry.TenantMode != AppTenantMode.Subdomain)
        {
            var domainTenant = await ResolveDomainTenantAsync(table.ProjectId, host, path, cancellationToken).ConfigureAwait(false);
            return domainTenant switch
            {
                OptionalTenantFound found => new AppRouteMatch(entry.Key, table.AuthKey, host, entry.Prefix, remainder, found.Tenant, AppEdgeHeaders.IsHostOwnedPath(remainder)),
                AppRouteTenantNotFound missing => missing,
                AppRouteNotFound notFound => notFound,
                AppRouteUnavailable unavailable => unavailable,
            };
        }

        if (_tenants is null)
        {
            return new AppRouteTenantNotFound();
        }

        var resolved = await _tenants.FromSubdomainAsync(entry.Key.ProjectId, label, cancellationToken).ConfigureAwait(false);
        return resolved switch
        {
            AppTenant tenant => new AppRouteMatch(entry.Key, table.AuthKey, host, entry.Prefix, remainder, tenant, AppEdgeHeaders.IsHostOwnedPath(remainder)),
            AppTenantMissing => new AppRouteTenantNotFound(),
            HostingError => new AppRouteUnavailable(),
        };
    }

    private async ValueTask<WildcardHostOwnedTenant> ResolveDomainTenantAsync(
        string expectedProjectId,
        string host,
        string path,
        CancellationToken cancellationToken)
    {
        if (_tenants is null)
        {
            return new OptionalTenantFound(null);
        }

        var linked = await _tenants.FromDomainAsync(host, path, cancellationToken).ConfigureAwait(false);
        return linked switch
        {
            AppTenant tenant => await _tenants.FromIdAsync(expectedProjectId, tenant.Id, cancellationToken).ConfigureAwait(false) switch
            {
                AppTenant matched => new OptionalTenantFound(matched),
                AppTenantMissing => new AppRouteTenantNotFound(),
                HostingError => new AppRouteUnavailable(),
            },
            AppDomainUnlinked => new OptionalTenantFound(null),
            AppTenantMissing => new AppRouteTenantNotFound(),
            HostingError => new AppRouteUnavailable(),
        };
    }

    private async ValueTask<WildcardHostOwnedTenant> ResolveWildcardHostOwnedTenantAsync(
        HostTable table,
        string label,
        CancellationToken cancellationToken)
    {
        var anyNonReserved = false;
        var anySubdomainTenant = false;
        foreach (var entry in table.Paths.Values)
        {
            if (entry.Reserved.Contains(label))
            {
                continue;
            }

            anyNonReserved = true;
            if (entry.TenantMode == AppTenantMode.Subdomain)
            {
                anySubdomainTenant = true;
            }
        }

        if (!anyNonReserved)
        {
            return new AppRouteNotFound();
        }

        if (!anySubdomainTenant)
        {
            return new OptionalTenantFound(null);
        }

        if (_tenants is null)
        {
            return new AppRouteTenantNotFound();
        }

        var resolved = await _tenants.FromSubdomainAsync(table.ProjectId, label, cancellationToken).ConfigureAwait(false);
        return resolved switch
        {
            AppTenant tenant => new OptionalTenantFound(tenant),
            AppTenantMissing => new AppRouteTenantNotFound(),
            HostingError => new AppRouteUnavailable(),
        };
    }

    private static bool TryMatchPrefix(
        FrozenDictionary<string, RouteEntry> paths,
        string path,
        out RouteEntry matched,
        out string remainder)
    {
        var lookup = paths.GetAlternateLookup<ReadOnlySpan<char>>();
        var candidate = path.Length > 1 ? path.AsSpan().TrimEnd('/') : path.AsSpan();

        while (candidate.Length > 1)
        {
            if (lookup.TryGetValue(candidate, out matched!))
            {
                var tail = path.Length == candidate.Length ? "/" : path[candidate.Length..];
                remainder = tail.Length == 0 ? "/" : tail;
                return true;
            }

            var slash = candidate.LastIndexOf('/');
            if (slash <= 0)
            {
                break;
            }

            candidate = candidate[..slash];
        }

        if (paths.TryGetValue(string.Empty, out matched!))
        {
            remainder = path;
            return true;
        }

        matched = null!;
        remainder = path;
        return false;
    }

    private bool IsPlatformHost(ReadOnlySpan<char> host) =>
        (_platformHost.Length > 0 && !_platformHost.Equals("localhost", StringComparison.OrdinalIgnoreCase) && InZone(host, _platformHost))
        || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || IPAddress.TryParse(host.Length >= 2 && host[0] == '[' && host[^1] == ']' ? host[1..^1] : host, out _);

    private readonly record struct OptionalTenantFound(AppTenant? Tenant);
    private readonly union WildcardHostOwnedTenant(OptionalTenantFound, AppRouteTenantNotFound, AppRouteNotFound, AppRouteUnavailable);
}
