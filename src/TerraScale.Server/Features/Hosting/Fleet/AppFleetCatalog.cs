using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using TerraScale.Engine;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Fleet;

internal sealed record AppFleetCatalogSnapshot(
    string Revision,
    HostingFleetApp[] Apps,
    int NeedsRedeploy,
    IReadOnlyDictionary<string, HostingFleetApp[]> ByProject)
{
    public static AppFleetCatalogSnapshot Empty { get; } = new(
        "0",
        [],
        0,
        new Dictionary<string, HostingFleetApp[]>(StringComparer.Ordinal));

    public (HostingFleetApp[] Page, string? NextCursor) Slice(string? cursor, int limit)
    {
        var bounded = Math.Clamp(limit, 1, AppFleetCatalog.MaxPageSize);
        if (Apps.Length == 0)
        {
            return ([], null);
        }

        var start = 0;
        if (!string.IsNullOrEmpty(cursor))
        {
            start = FindAfter(Apps, cursor);
        }

        if (start >= Apps.Length)
        {
            return ([], null);
        }

        var take = Math.Min(bounded, Apps.Length - start);
        var page = new HostingFleetApp[take];
        Array.Copy(Apps, start, page, 0, take);
        var nextCursor = start + take < Apps.Length ? page[take - 1].Id : null;
        return (page, nextCursor);
    }

    private static int FindAfter(HostingFleetApp[] apps, string cursor)
    {
        var low = 0;
        var high = apps.Length;
        while (low < high)
        {
            var mid = low + ((high - low) / 2);
            if (string.CompareOrdinal(apps[mid].Id, cursor) <= 0)
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }

        return low;
    }
}

internal sealed partial class AppFleetCatalog : IDisposable
{
    public const int MaxPageSize = 5_000;
    private const int QueryPageSize = 1_000;
    private const int MaxHostsPerApp = 5;

    private readonly DocumentEngine _engine;
    private readonly string _databaseKey;
    private readonly AppOrigins _origins;
    private readonly TimeProvider _time;
    private readonly IDisposable _localSub;
    private readonly IDisposable _remoteSub;
    private readonly IDisposable _restoredSub;
    private readonly Lock _stateLock = new();
    private readonly SemaphoreSlim _loadGate = new(1, 1);

    private readonly Dictionary<string, RawAppEntry> _apps = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _projectNames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DomainClaimEntry> _domainClaims = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DomainRouteEntry> _domainRoutes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dirtyApps = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dirtyProjects = new(StringComparer.Ordinal);

    private AppFleetCatalogSnapshot? _cachedSnapshot;
    private DateTimeOffset? _nextPreviewExpiry;
    private bool _hydrated;
    private bool _fullReloadNeeded = true;
    private bool _domainsDirty;
    private bool _snapshotDirty = true;
    private long _commitGeneration;
    private long _fullScans;
    private long _targetedReads;
    private int _disposed;

    public AppFleetCatalog(
        DocumentEngine engine,
        HostingDatabase database,
        AppOrigins origins,
        TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(origins);
        ArgumentNullException.ThrowIfNull(time);

        _engine = engine;
        _databaseKey = database.DatabaseKey;
        _origins = origins;
        _time = time;
        _localSub = engine.AddLocalCommitListener(OnCommitted);
        _remoteSub = engine.AddRemoteApplyListener(OnCommitted);
        _restoredSub = engine.AddDatabaseRestoredListener(OnRestored);
    }

    public long FullScans => Interlocked.Read(ref _fullScans);

    public long TargetedReads => Interlocked.Read(ref _targetedReads);

    public async ValueTask<AppFleetCatalogSnapshot> GetSnapshotAsync(CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        if (TryGetFreshSnapshot(now, out var cached))
        {
            return cached;
        }

        await _loadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            now = _time.GetUtcNow();
            if (TryGetFreshSnapshot(now, out cached))
            {
                return cached;
            }

            bool needFull;
            bool needDomains;
            string[] dirtyApps;
            string[] dirtyProjects;
            long startGen;

            lock (_stateLock)
            {
                needFull = !_hydrated || _fullReloadNeeded;
                needDomains = !needFull && _domainsDirty;
                dirtyApps = needFull || _dirtyApps.Count == 0 ? [] : [.. _dirtyApps];
                dirtyProjects = needFull || _dirtyProjects.Count == 0 ? [] : [.. _dirtyProjects];
                startGen = _commitGeneration;
            }

            if (needFull)
            {
                await HydrateAllAsync(startGen, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                if (dirtyApps.Length > 0)
                {
                    await RefreshAppsAsync(dirtyApps, cancellationToken).ConfigureAwait(false);
                }

                if (dirtyProjects.Length > 0)
                {
                    await RefreshProjectsAsync(dirtyProjects, cancellationToken).ConfigureAwait(false);
                }

                if (needDomains)
                {
                    await RefreshDomainsAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            return BuildAndCacheSnapshot(_time.GetUtcNow());
        }
        finally
        {
            _loadGate.Release();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _localSub.Dispose();
        _remoteSub.Dispose();
        _restoredSub.Dispose();
        _loadGate.Dispose();
    }

    private bool TryGetFreshSnapshot(DateTimeOffset now, out AppFleetCatalogSnapshot snapshot)
    {
        lock (_stateLock)
        {
            if (_hydrated
                && !_fullReloadNeeded
                && !_snapshotDirty
                && !_domainsDirty
                && _dirtyApps.Count == 0
                && _dirtyProjects.Count == 0
                && _cachedSnapshot is { } ready
                && (_nextPreviewExpiry is null || now < _nextPreviewExpiry.Value))
            {
                snapshot = ready;
                return true;
            }
        }

        snapshot = AppFleetCatalogSnapshot.Empty;
        return false;
    }

    private AppFleetCatalogSnapshot BuildAndCacheSnapshot(DateTimeOffset now)
    {
        lock (_stateLock)
        {
            var claimedHosts = new Dictionary<string, string>(_domainClaims.Count, StringComparer.Ordinal);
            foreach (var claim in _domainClaims.Values)
            {
                claimedHosts[claim.Host] = claim.ProjectId;
            }

            var customHostsByApp = new Dictionary<string, List<DomainRouteEntry>>(StringComparer.Ordinal);
            foreach (var route in _domainRoutes.Values)
            {
                if (!claimedHosts.TryGetValue(route.Host, out var ownerProject)
                    || !string.Equals(ownerProject, route.ProjectId, StringComparison.Ordinal))
                {
                    continue;
                }

                var appId = new AppKey(route.ProjectId, route.App).Id;
                if (!customHostsByApp.TryGetValue(appId, out var list))
                {
                    list = [];
                    customHostsByApp[appId] = list;
                }

                list.Add(route);
            }

            var apps = new HostingFleetApp[_apps.Count];
            var needsRedeploy = 0;
            DateTimeOffset? nextExpiry = null;
            var index = 0;

            foreach (var raw in _apps.Values)
            {
                var projectName = _projectNames.GetValueOrDefault(raw.ProjectId) ?? string.Empty;
                var activePreviews = 0;
                for (var p = 0; p < raw.PreviewExpiries.Length; p++)
                {
                    var expiresAt = raw.PreviewExpiries[p];
                    if (expiresAt > now)
                    {
                        activePreviews++;
                        if (nextExpiry is null || expiresAt < nextExpiry.Value)
                        {
                            nextExpiry = expiresAt;
                        }
                    }
                }

                var (hosts, routeCount) = ComputeHostsAndRoutes(raw, customHostsByApp.GetValueOrDefault(raw.Id));
                if (raw.NeedsRedeploy)
                {
                    needsRedeploy++;
                }

                apps[index++] = new HostingFleetApp(
                    raw.Id,
                    raw.ProjectId,
                    projectName,
                    raw.Name,
                    _origins.Url(new AppKey(raw.ProjectId, raw.Name)),
                    raw.Version,
                    raw.DeployedAt,
                    raw.CreatedAt,
                    raw.Releases,
                    raw.NeedsRedeploy,
                    raw.Instances,
                    raw.ModuleBytes,
                    raw.AssetBytes,
                    hosts,
                    routeCount,
                    raw.Tenancy,
                    raw.Crons,
                    raw.Queues,
                    raw.RolloutPercent,
                    activePreviews,
                    raw.Pins);
            }

            Array.Sort(apps, static (a, b) => string.CompareOrdinal(a.Id, b.Id));

            var byProjectLists = new Dictionary<string, List<HostingFleetApp>>(StringComparer.Ordinal);
            for (var i = 0; i < apps.Length; i++)
            {
                var item = apps[i];
                if (!byProjectLists.TryGetValue(item.ProjectId, out var list))
                {
                    list = [];
                    byProjectLists[item.ProjectId] = list;
                }

                list.Add(item);
            }

            var byProject = new Dictionary<string, HostingFleetApp[]>(byProjectLists.Count, StringComparer.Ordinal);
            foreach (var (projectId, list) in byProjectLists)
            {
                byProject[projectId] = [.. list];
            }

            var revision = ComputeRevision(apps);
            var snapshot = new AppFleetCatalogSnapshot(revision, apps, needsRedeploy, byProject);
            _cachedSnapshot = snapshot;
            _nextPreviewExpiry = nextExpiry;
            _snapshotDirty = false;
            return snapshot;
        }
    }

    private static (string[] Hosts, int RouteCount) ComputeHostsAndRoutes(
        RawAppEntry app,
        List<DomainRouteEntry>? customRoutes)
    {
        if (app.ManifestRouteKeys.Length == 0 && (customRoutes is null || customRoutes.Count == 0))
        {
            return ([], 0);
        }

        var hostSet = new HashSet<string>(StringComparer.Ordinal);
        var routeKeys = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < app.ManifestHosts.Length; i++)
        {
            hostSet.Add(app.ManifestHosts[i]);
        }

        for (var i = 0; i < app.ManifestRouteKeys.Length; i++)
        {
            routeKeys.Add(app.ManifestRouteKeys[i]);
        }

        if (customRoutes is not null)
        {
            for (var i = 0; i < customRoutes.Count; i++)
            {
                var route = customRoutes[i];
                hostSet.Add(route.Host);
                routeKeys.Add(route.Host + "\n" + route.Path);
            }
        }

        var sortedHosts = new string[hostSet.Count];
        hostSet.CopyTo(sortedHosts);
        Array.Sort(sortedHosts, StringComparer.Ordinal);
        if (sortedHosts.Length > MaxHostsPerApp)
        {
            sortedHosts = sortedHosts[..MaxHostsPerApp];
        }

        return (sortedHosts, routeKeys.Count);
    }

    private static string ComputeRevision(HostingFleetApp[] apps)
    {
        if (apps.Length == 0)
        {
            return "0";
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> numBuf = stackalloc byte[8];
        for (var i = 0; i < apps.Length; i++)
        {
            var app = apps[i];
            AppendText(hash, app.Id);
            AppendText(hash, app.ProjectName);
            AppendText(hash, app.Url);
            AppendText(hash, app.Version);
            AppendInt64(hash, numBuf, app.DeployedAt.ToUnixTimeMilliseconds());
            AppendInt64(hash, numBuf, app.CreatedAt.ToUnixTimeMilliseconds());
            AppendInt64(hash, numBuf, app.Releases);
            AppendInt64(hash, numBuf, app.NeedsRedeploy ? 1 : 0);
            AppendText(hash, app.Instances);
            AppendInt64(hash, numBuf, app.ModuleBytes);
            AppendInt64(hash, numBuf, app.AssetBytes);
            AppendInt64(hash, numBuf, app.Hosts.Count);
            for (var h = 0; h < app.Hosts.Count; h++)
            {
                AppendText(hash, app.Hosts[h]);
            }

            AppendInt64(hash, numBuf, app.RouteCount);
            AppendInt64(hash, numBuf, app.Tenancy ? 1 : 0);
            AppendInt64(hash, numBuf, app.Crons);
            AppendInt64(hash, numBuf, app.Queues);
            AppendInt64(hash, numBuf, app.RolloutPercent ?? -1);
            AppendInt64(hash, numBuf, app.Previews);
            AppendInt64(hash, numBuf, app.Pins);
        }

        Span<byte> digest = stackalloc byte[32];
        hash.GetHashAndReset(digest);
        return Convert.ToHexStringLower(digest[..8]);
    }

    private static void AppendText(IncrementalHash hash, string value)
    {
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lenBuf, value.Length);
        hash.AppendData(lenBuf);
        if (value.Length > 0)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(value));
        }
    }

    private static void AppendInt64(IncrementalHash hash, Span<byte> buffer, long value)
    {
        BinaryPrimitives.WriteInt64LittleEndian(buffer, value);
        hash.AppendData(buffer);
    }

    private sealed record RawAppEntry(
        string Id,
        string ProjectId,
        string Name,
        string Version,
        DateTimeOffset DeployedAt,
        DateTimeOffset CreatedAt,
        int Releases,
        bool NeedsRedeploy,
        string Instances,
        long ModuleBytes,
        long AssetBytes,
        string[] ManifestHosts,
        string[] ManifestRouteKeys,
        bool Tenancy,
        int Crons,
        int Queues,
        int? RolloutPercent,
        DateTimeOffset[] PreviewExpiries,
        int Pins);

    private sealed record DomainClaimEntry(string Host, string ProjectId);

    private sealed record DomainRouteEntry(string ProjectId, string App, string Host, string Path);
}
