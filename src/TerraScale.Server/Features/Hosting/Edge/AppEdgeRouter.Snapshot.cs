using System.Collections.Frozen;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Identity;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Edge;

internal sealed partial class AppEdgeRouter
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record OperatorBinding(
        string Host,
        string ProjectId,
        string App,
        string Path = "/",
        string? Tenant = null,
        IReadOnlyList<string>? Reserved = null);

    private sealed class MutableHost(string projectId)
    {
        public string ProjectId { get; } = projectId;
        public Dictionary<string, RouteEntry> Paths { get; } = new(StringComparer.Ordinal);
    }

    private async ValueTask EnsureCurrentAsync(CancellationToken cancellationToken)
    {
        var needsRefresh = Volatile.Read(ref _dirty) != 0;
        if (!needsRefresh && _operatorRoutesFile is not null)
        {
            var now = _time.GetTimestamp();
            if (now >= Volatile.Read(ref _nextFileCheck))
            {
                Volatile.Write(ref _nextFileCheck, now + (long)(ReloadInterval.TotalSeconds * _time.TimestampFrequency));
                try
                {
                    if (File.GetLastWriteTimeUtc(_operatorRoutesFile) != _operatorModified)
                    {
                        needsRefresh = true;
                    }
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }

        if (!needsRefresh)
        {
            return;
        }

        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await RefreshCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private async ValueTask<bool> RefreshCoreAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<AppEdgeStaticRoute> operatorList;
        var modified = _operatorModified;
        if (_staticOperatorRoutes is not null)
        {
            operatorList = _staticOperatorRoutes;
        }
        else if (_operatorRoutesFile is not null)
        {
            if (!TryLoadOperatorFile(_operatorRoutesFile, out operatorList, out modified))
            {
                return false;
            }
        }
        else
        {
            operatorList = [];
        }

        AppDomainSet? domains = null;
        if (_domainStore is not null)
        {
            var listed = await _domainStore.ListAllAsync(cancellationToken).ConfigureAwait(false);
            switch (listed)
            {
                case AppDomainSet set:
                    domains = set;
                    break;
                case AppDomainError:
                    return false;
            }
        }

        var manifestRoutes = new List<(string ProjectId, AppKey Key, AppRouteBinding Route)>();
        if (_releaseStore is not null && domains is { Claims.Count: > 0 })
        {
            var claimedProjects = new HashSet<string>(StringComparer.Ordinal);
            foreach (var claim in domains.Claims)
            {
                claimedProjects.Add(claim.ProjectId);
            }

            foreach (var projectId in claimedProjects)
            {
                var appsOutcome = await _releaseStore.ListAsync(projectId, cancellationToken).ConfigureAwait(false);
                switch (appsOutcome)
                {
                    case AppReleaseAppRecords apps:
                        foreach (var app in apps.Items)
                        {
                            var active = app.Releases[0];
                            if (active.NeedsRedeploy || active.Manifest is not { ValueKind: JsonValueKind.Object })
                            {
                                continue;
                            }

                            if (AppEdgeManifestCache.GetOrParse(active) is AppManifest manifest)
                            {
                                foreach (var route in manifest.Routes)
                                {
                                    manifestRoutes.Add((projectId, app.Key, route));
                                }
                            }
                        }

                        break;
                    case HostingError:
                        return false;
                }
            }
        }

        Volatile.Write(ref _snapshot, BuildSnapshot(operatorList, domains, manifestRoutes));
        _operatorModified = modified;
        Interlocked.Exchange(ref _dirty, 0);
        return true;
    }

    private RouteSnapshot BuildSnapshot(
        IReadOnlyList<AppEdgeStaticRoute> operatorRoutes,
        AppDomainSet? domains,
        IReadOnlyList<(string ProjectId, AppKey Key, AppRouteBinding Route)> manifestRoutes)
    {
        var exact = new Dictionary<string, MutableHost>(StringComparer.Ordinal);
        var wildcard = new Dictionary<string, MutableHost>(StringComparer.Ordinal);

        foreach (var route in operatorRoutes)
        {
            if (NormalizePattern(route.Host) is not { } hostPattern || NormalizeMount(route.Path) is not { } prefix)
            {
                continue;
            }

            var isWildcard = hostPattern.StartsWith("*.", StringComparison.Ordinal);
            TryAddEntry(
                isWildcard ? wildcard : exact,
                hostPattern,
                route.Key,
                prefix,
                isWildcard ? route.Tenant : AppTenantMode.None,
                BuildReservedSet(route.Reserved));
        }

        var exactClaims = new Dictionary<string, string>(StringComparer.Ordinal);
        var wildcardClaims = new Dictionary<string, string>(StringComparer.Ordinal);
        if (domains is not null)
        {
            foreach (var claim in domains.Claims)
            {
                if (NormalizePattern(claim.Host) is not { } claimHost || IsReservedZone(ZoneOf(claimHost)))
                {
                    continue;
                }

                if (claimHost.StartsWith("*.", StringComparison.Ordinal))
                {
                    wildcardClaims[claimHost] = claim.ProjectId;
                }
                else
                {
                    exactClaims[claimHost] = claim.ProjectId;
                }
            }
        }

        var manifestMeta = new Dictionary<(string ProjectId, string Host, string Prefix, string App), AppRouteBinding>();
        foreach (var (projectId, key, binding) in manifestRoutes)
        {
            if (NormalizePattern(binding.Host) is not { } hostPattern || NormalizeMount(binding.Path) is not { } prefix)
            {
                continue;
            }

            manifestMeta.TryAdd((projectId, hostPattern, prefix, key.Name), binding);
        }

        if (domains is not null)
        {
            foreach (var record in domains.Records)
            {
                if (NormalizePattern(record.Host) is not { } hostPattern
                    || NormalizeMount(record.Path) is not { } prefix
                    || !IsProjectVerifiedForHost(record.ProjectId, hostPattern, exactClaims, wildcardClaims))
                {
                    continue;
                }

                var isWildcard = hostPattern.StartsWith("*.", StringComparison.Ordinal);
                var tenantMode = AppTenantMode.None;
                var reserved = FrozenSet<string>.Empty;
                if (manifestMeta.TryGetValue((record.ProjectId, hostPattern, prefix, record.App), out var matchedManifest))
                {
                    tenantMode = isWildcard ? matchedManifest.Tenant : AppTenantMode.None;
                    reserved = BuildReservedSet(matchedManifest.Reserved);
                }

                var key = new AppKey(record.ProjectId.ToUpperInvariant(), record.App);
                TryAddEntry(isWildcard ? wildcard : exact, hostPattern, key, prefix, tenantMode, reserved);
            }
        }

        var orderedManifest = manifestRoutes
            .OrderBy(static item => item.Key.ProjectId, StringComparer.Ordinal)
            .ThenBy(static item => item.Key.Name, StringComparer.Ordinal)
            .ThenBy(static item => item.Route.Host, StringComparer.Ordinal)
            .ThenBy(static item => item.Route.Path, StringComparer.Ordinal);

        foreach (var (projectId, key, binding) in orderedManifest)
        {
            if (NormalizePattern(binding.Host) is not { } hostPattern
                || NormalizeMount(binding.Path) is not { } prefix
                || !IsProjectVerifiedForHost(projectId, hostPattern, exactClaims, wildcardClaims))
            {
                continue;
            }

            var isWildcard = hostPattern.StartsWith("*.", StringComparison.Ordinal);
            TryAddEntry(
                isWildcard ? wildcard : exact,
                hostPattern,
                key,
                prefix,
                isWildcard ? binding.Tenant : AppTenantMode.None,
                BuildReservedSet(binding.Reserved));
        }

        return new RouteSnapshot(FreezeHosts(exact), FreezeHosts(wildcard));
    }

    private static bool IsProjectVerifiedForHost(
        string projectId,
        string hostPattern,
        Dictionary<string, string> exactClaims,
        Dictionary<string, string> wildcardClaims)
    {
        if (hostPattern.StartsWith("*.", StringComparison.Ordinal))
        {
            return wildcardClaims.TryGetValue(hostPattern, out var owner)
                && string.Equals(owner, projectId, StringComparison.Ordinal);
        }

        if (exactClaims.TryGetValue(hostPattern, out var exactOwner))
        {
            return string.Equals(exactOwner, projectId, StringComparison.Ordinal);
        }

        var dot = hostPattern.IndexOf('.');
        return dot > 0
            && wildcardClaims.TryGetValue("*" + hostPattern[dot..], out var wildcardOwner)
            && string.Equals(wildcardOwner, projectId, StringComparison.Ordinal);
    }

    private static void TryAddEntry(
        Dictionary<string, MutableHost> table,
        string hostPattern,
        AppKey key,
        string prefix,
        AppTenantMode tenantMode,
        FrozenSet<string> reserved)
    {
        if (!table.TryGetValue(hostPattern, out var bucket))
        {
            bucket = new MutableHost(key.ProjectId);
            table.Add(hostPattern, bucket);
        }

        if (!string.Equals(bucket.ProjectId, key.ProjectId, StringComparison.Ordinal))
        {
            return;
        }

        bucket.Paths.TryAdd(prefix, new RouteEntry(key, prefix, tenantMode, reserved));
    }

    private static FrozenDictionary<string, HostTable> FreezeHosts(Dictionary<string, MutableHost> source)
    {
        var result = new Dictionary<string, HostTable>(source.Count, StringComparer.Ordinal);
        foreach (var (host, bucket) in source)
        {
            result.Add(host, new HostTable(bucket.ProjectId, SelectAuthKey(bucket.Paths), bucket.Paths.ToFrozenDictionary(StringComparer.Ordinal)));
        }

        return result.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static AppKey SelectAuthKey(Dictionary<string, RouteEntry> paths)
    {
        if (paths.TryGetValue(string.Empty, out var root))
        {
            return root.Key;
        }

        AppKey? best = null;
        foreach (var entry in paths.Values)
        {
            if (best is null || string.CompareOrdinal(entry.Key.Name, best.Name) < 0)
            {
                best = entry.Key;
            }
        }

        return best!;
    }

    private bool TryLoadOperatorFile(string file, out IReadOnlyList<AppEdgeStaticRoute> routes, out DateTime modified)
    {
        routes = [];
        modified = _operatorModified;
        try
        {
            modified = File.GetLastWriteTimeUtc(file);
            using var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > MaxOperatorFileBytes)
            {
                return false;
            }

            var bindings = JsonSerializer.Deserialize<OperatorBinding[]>(stream, HostingJson.Options);
            if (bindings is null)
            {
                return false;
            }

            var parsed = new List<AppEdgeStaticRoute>(bindings.Length);
            foreach (var binding in bindings)
            {
                if (binding is not { Host.Length: > 0 }
                    || !AppOrigins.IsValidName(binding.App)
                    || !AppOrigins.IsValidProjectId(binding.ProjectId)
                    || NormalizePattern(binding.Host) is not { } hostPattern
                    || NormalizeMount(binding.Path) is null
                    || IsReservedZone(ZoneOf(hostPattern)) && !AppPlatformHosts.Allows(hostPattern, binding.ProjectId, _platformHost))
                {
                    return false;
                }

                var tenant = AppTenantMode.None;
                if (!string.IsNullOrEmpty(binding.Tenant))
                {
                    if (string.Equals(binding.Tenant, "subdomain", StringComparison.Ordinal))
                    {
                        if (!hostPattern.StartsWith("*.", StringComparison.Ordinal))
                        {
                            return false;
                        }

                        tenant = AppTenantMode.Subdomain;
                    }
                    else if (!string.Equals(binding.Tenant, "none", StringComparison.Ordinal))
                    {
                        return false;
                    }
                }

                parsed.Add(new AppEdgeStaticRoute(
                    hostPattern,
                    new AppKey(binding.ProjectId.ToUpperInvariant(), binding.App),
                    binding.Path,
                    tenant,
                    binding.Reserved));
            }

            routes = parsed;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private bool IsReservedZone(string zone) =>
        InZone(zone, "localhost")
        || (_platformHost.Length > 0 && (InZone(zone, _platformHost) || InZone(_platformHost, zone)))
        || (_origins.Enabled && _origins.Owns(zone));

    private static bool TryExtractHost(HostString hostString, out string host, out bool isBracketedIp)
    {
        isBracketedIp = false;
        var raw = hostString.Value;
        if (string.IsNullOrEmpty(raw))
        {
            host = string.Empty;
            return false;
        }

        var span = raw.AsSpan();
        if (span[0] == '[')
        {
            var close = span.IndexOf(']');
            if (close <= 1 || (close + 1 < span.Length && (span[close + 1] != ':' || !IsAsciiDigits(span[(close + 2)..]))))
            {
                host = string.Empty;
                return false;
            }

            isBracketedIp = IPAddress.TryParse(span[1..close], out _);
            host = string.Empty;
            return false;
        }

        var colon = span.IndexOf(':');
        if (colon >= 0)
        {
            var port = span[(colon + 1)..];
            if (port.IsEmpty || !IsAsciiDigits(port))
            {
                host = string.Empty;
                return false;
            }

            span = span[..colon];
        }

        span = span.TrimEnd('.');
        if (span.IsEmpty)
        {
            host = string.Empty;
            return false;
        }

        host = new string(span).ToLowerInvariant();
        return true;
    }

    private static string? NormalizeRawHost(string host) =>
        string.IsNullOrWhiteSpace(host) ? null : TryExtractHost(new HostString(host.Trim()), out var normalized, out _) ? normalized : null;

    private static string? NormalizeRequestPath(string? rawPath)
    {
        var path = string.IsNullOrEmpty(rawPath) ? "/" : rawPath;
        return path[0] == '/' ? path : null;
    }

    private static string? NormalizePattern(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim().TrimEnd('.').ToLowerInvariant();
        if (trimmed.Length is 0 or > 253)
        {
            return null;
        }

        var isWildcard = trimmed.StartsWith("*.", StringComparison.Ordinal);
        var zone = isWildcard ? trimmed[2..] : trimmed;
        if (zone.Contains('*') || !AppOrigins.IsValidDomain(zone) || zone == "localhost")
        {
            return null;
        }

        return isWildcard ? "*." + zone : zone;
    }

    private static string? NormalizeMount(string? path)
    {
        var value = string.IsNullOrWhiteSpace(path) ? "/" : path.Trim();
        if (value == "/")
        {
            return string.Empty;
        }

        if (value.Length is < 2 or > 1024 || value[0] != '/' || value[^1] == '/')
        {
            return null;
        }

        foreach (var part in value[1..].Split('/'))
        {
            if (part.Length == 0 || part[0] == '_')
            {
                return null;
            }

            for (var i = 0; i < part.Length; i++)
            {
                var c = part[i];
                if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))
                {
                    return null;
                }
            }
        }

        return value;
    }

    private static FrozenSet<string> BuildReservedSet(IReadOnlyList<string>? reserved)
    {
        if (reserved is not { Count: > 0 })
        {
            return FrozenSet<string>.Empty;
        }

        var set = new HashSet<string>(reserved.Count, StringComparer.Ordinal);
        for (var i = 0; i < reserved.Count; i++)
        {
            if (AppTenants.NormalizeSlug(reserved[i]) is { } normalized)
            {
                set.Add(normalized);
            }
        }

        return set.Count == 0 ? FrozenSet<string>.Empty : set.ToFrozenSet(StringComparer.Ordinal);
    }

    private static string ZoneOf(string hostPattern) =>
        hostPattern.StartsWith("*.", StringComparison.Ordinal) ? hostPattern[2..] : hostPattern;

    private static bool InZone(ReadOnlySpan<char> host, string zone) =>
        host.Equals(zone, StringComparison.OrdinalIgnoreCase)
        || (host.Length > zone.Length
            && host[host.Length - zone.Length - 1] == '.'
            && host.EndsWith(zone, StringComparison.OrdinalIgnoreCase));

    private static bool IsAsciiDigits(ReadOnlySpan<char> value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (!char.IsAsciiDigit(value[i]))
            {
                return false;
            }
        }

        return true;
    }

    private void OnCommit(CommittedOpBatch batch)
    {
        if (_database is null || !string.Equals(batch.DatabaseKey, _database.DatabaseKey, StringComparison.Ordinal))
        {
            return;
        }

        for (var i = 0; i < batch.Entries.Count; i++)
        {
            var entry = batch.Entries[i];
            if (entry.Collection is AppDomainStore.Routes or AppDomainStore.Claims or HostingSchema.Apps
                or CommittedOpBatch.CollectionInvalidated
                || (entry.Collection == SystemStore.ProjectsCol && entry.Kind == OpLogKinds.DocumentDelete))
            {
                Invalidate();
                return;
            }
        }
    }

    private void OnRestored(DatabaseRestoredEvent restored)
    {
        if (_database is not null && string.Equals(restored.DatabaseKey, _database.DatabaseKey, StringComparison.Ordinal))
        {
            Invalidate();
        }
    }
}
