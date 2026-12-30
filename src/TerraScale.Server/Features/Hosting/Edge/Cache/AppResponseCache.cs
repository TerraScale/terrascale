using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Edge.Cache;

public sealed partial class AppResponseCache : IAppResponseCache
{
    private static readonly object FlightItemKey = new();

    private readonly AppCacheOptions _options;
    private readonly TimeProvider _time;
    private readonly AppCacheMetrics _metrics;
    private readonly Lock _gate = new();
    private readonly Dictionary<AppKey, AppBucket> _apps = new();
    private readonly Dictionary<AppKey, long> _purgeEpochs = new();
    private readonly Dictionary<(AppKey App, string Tenant), long> _tenantPurgeEpochs = new();
    private readonly Dictionary<AppCacheKey, Flight> _inFlight = new();
    private long _totalBytes;
    private AppCacheRelay? _relay;

    public AppResponseCache(
        TimeProvider timeProvider,
        AppCacheOptions? options = null,
        AppCacheMetrics? metrics = null)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _time = timeProvider;
        _options = options ?? new AppCacheOptions();
        _metrics = metrics ?? new AppCacheMetrics();
    }

    public AppCacheOptions Options => _options;
    public AppCacheMetrics Metrics => _metrics;

    public long TotalBytes
    {
        get
        {
            lock (_gate)
            {
                return _totalBytes;
            }
        }
    }

    public long AppBytes(AppKey key)
    {
        lock (_gate)
        {
            return _apps.TryGetValue(key, out var bucket) ? bucket.Bytes : 0;
        }
    }

    public int AppEntryCount(AppKey key)
    {
        lock (_gate)
        {
            return _apps.TryGetValue(key, out var bucket) ? bucket.EntryCount : 0;
        }
    }

    public int InFlightCount
    {
        get
        {
            lock (_gate)
            {
                return _inFlight.Count;
            }
        }
    }

    internal void AttachRelay(AppCacheRelay? relay) => Volatile.Write(ref _relay, relay);

    ValueTask<bool> IAppResponseCache.TryServeAsync(AppEdgeRequest request, CancellationToken cancellationToken) =>
        TryServeAsync(request, cancellationToken);

    void IAppResponseCache.Store(AppEdgeRequest request, AppCallOutput output) =>
        Store(request, output);

    internal async ValueTask<bool> TryServeAsync(AppEdgeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var requestBypass = AppCacheRules.CheckRequest(request);
        if (requestBypass is not null)
        {
            SetBypass(request.Http.Response, requestBypass);
            return false;
        }

        if (!AppCacheKeyBuilder.TryBuild(request, _options, out var key, out var keyBypass))
        {
            SetBypass(request.Http.Response, keyBypass!);
            return false;
        }

        var isHead = HttpMethods.IsHead(request.Http.Request.Method);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            CachedSnapshot? hitSnapshot = null;
            string? varyBypass = null;
            Flight? waitFlight = null;
            var becameLeader = false;
            var becameRefresher = false;

            lock (_gate)
            {
                var now = _time.GetTimestamp();
                if (TryLookupLocked(key, request.Http.Request.Headers, now, out hitSnapshot, out var matchedNode, out varyBypass))
                {
                    if (hitSnapshot is null && varyBypass is not null)
                    {
                        break;
                    }

                    if (hitSnapshot is { Stale: true }
                        && matchedNode is not null
                        && !isHead
                        && !AppCacheRules.MatchesIfNoneMatch(request.Http.Request.Headers.IfNoneMatch, hitSnapshot.Entry.ETag)
                        && (!matchedNode.Revalidating || now >= matchedNode.RevalidateLeaseUntilTicks)
                        && now >= matchedNode.RevalidateAfterTicks)
                    {
                        var leaseTicks = ToTicks(_options.MaxLeaderLease);
                        matchedNode.Revalidating = true;
                        matchedNode.RevalidateLeaseUntilTicks = now + leaseTicks;
                        var appEpoch = _purgeEpochs.GetValueOrDefault(key.App);
                        var tenantEpoch = key.Tenant.Length > 0 ? _tenantPurgeEpochs.GetValueOrDefault((key.App, key.Tenant)) : 0;
                        request.Http.Items[FlightItemKey] = new Flight(key, appEpoch, tenantEpoch, now + leaseTicks, matchedNode);
                        hitSnapshot = null;
                        becameRefresher = true;
                    }
                }
                else if (isHead)
                {
                    _metrics.Miss();
                    SetMissHeader(request.Http.Response);
                    return false;
                }
                else if (_inFlight.TryGetValue(key, out var active) && now < active.ExpiresAtTicks)
                {
                    waitFlight = active;
                }
                else
                {
                    if (active is not null)
                    {
                        active.Complete(FlightOutcome.Expired);
                        _inFlight.Remove(key);
                    }

                    var appEpoch = _purgeEpochs.GetValueOrDefault(key.App);
                    var tenantEpoch = key.Tenant.Length > 0 ? _tenantPurgeEpochs.GetValueOrDefault((key.App, key.Tenant)) : 0;
                    var leaseTicks = ToTicks(_options.MaxLeaderLease);
                    var created = new Flight(key, appEpoch, tenantEpoch, now + leaseTicks, refreshTarget: null);
                    _inFlight[key] = created;
                    request.Http.Items[FlightItemKey] = created;
                    becameLeader = true;
                }
            }

            if (varyBypass is not null)
            {
                SetBypass(request.Http.Response, varyBypass);
                return false;
            }

            if (hitSnapshot is not null)
            {
                await WriteCachedAsync(request.Http, hitSnapshot, isHead, cancellationToken).ConfigureAwait(false);
                return true;
            }

            if (becameRefresher)
            {
                RegisterFlightCleanup(request.Http);
                _metrics.StaleRefresh();
                SetMissHeader(request.Http.Response);
                return false;
            }

            if (becameLeader)
            {
                RegisterFlightCleanup(request.Http);
                _metrics.Miss();
                SetMissHeader(request.Http.Response);
                return false;
            }

            if (waitFlight is not null)
            {
                var outcome = await WaitForFlightAsync(waitFlight, cancellationToken).ConfigureAwait(false);
                if (outcome == FlightOutcome.Stored)
                {
                    CachedSnapshot? coalescedSnapshot = null;
                    string? coalescedVaryBypass = null;
                    lock (_gate)
                    {
                        TryLookupLocked(key, request.Http.Request.Headers, _time.GetTimestamp(), out coalescedSnapshot, out _, out coalescedVaryBypass);
                    }

                    if (coalescedVaryBypass is not null)
                    {
                        SetBypass(request.Http.Response, coalescedVaryBypass);
                        return false;
                    }

                    if (coalescedSnapshot is not null)
                    {
                        _metrics.SingleFlightCoalesced();
                        await WriteCachedAsync(request.Http, coalescedSnapshot, isHead, cancellationToken).ConfigureAwait(false);
                        return true;
                    }

                    continue;
                }

                if (outcome == FlightOutcome.TimedOut)
                {
                    _metrics.SingleFlightTimeout();
                }

                _metrics.Miss();
                SetMissHeader(request.Http.Response);
                return false;
            }
        }

        _metrics.Miss();
        SetMissHeader(request.Http.Response);
        return false;
    }

    internal void Store(AppEdgeRequest request, AppCallOutput output)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(output);

        var flight = TakeFlight(request.Http);
        var stored = false;
        try
        {
            StripTagsHeader(request.Http.Response);

            if (HttpMethods.IsHead(request.Http.Request.Method))
            {
                return;
            }

            var requestBypass = AppCacheRules.CheckRequest(request);
            if (requestBypass is not null)
            {
                SetBypass(request.Http.Response, requestBypass);
                return;
            }

            if (!AppCacheKeyBuilder.TryBuild(request, _options, out var key, out var keyBypass))
            {
                SetBypass(request.Http.Response, keyBypass!);
                return;
            }

            var decision = AppCacheRules.EvaluateResponse(output, _options);
            if (decision is not AppCacheCacheable cacheable)
            {
                var bypass = decision switch
                {
                    AppCacheBypass rejected => rejected.Reason,
                    AppCacheCacheable => "unknown",
                };
                _metrics.StoreRejected();
                SetBypass(request.Http.Response, bypass);
                return;
            }

            var prepared = cacheable.Entry;

            if (!AppCacheKeyBuilder.TryBuildVariantKey(
                    request.Http.Request.Headers,
                    prepared.VaryFlags,
                    _options.MaxVaryValueLength,
                    out var variantKey))
            {
                _metrics.StoreRejected();
                SetBypass(request.Http.Response, "vary_too_long");
                return;
            }

            var entryBytes = EstimateEntryBytes(key, variantKey, prepared);
            if (entryBytes > _options.MaxAppBytes || entryBytes > _options.MaxServerBytes)
            {
                _metrics.StoreRejected();
                SetBypass(request.Http.Response, "too_large");
                return;
            }

            var now = _time.GetTimestamp();
            var freshUntil = now + ToTicks(prepared.SMaxAge);
            var staleUntil = freshUntil + ToTicks(prepared.StaleWhileRevalidate);

            lock (_gate)
            {
                var currentAppEpoch = _purgeEpochs.GetValueOrDefault(key.App);
                var currentTenantEpoch = key.Tenant.Length > 0 ? _tenantPurgeEpochs.GetValueOrDefault((key.App, key.Tenant)) : 0;
                if (flight is not null && (currentAppEpoch != flight.AppEpoch || currentTenantEpoch != flight.TenantEpoch))
                {
                    _metrics.StoreRejected();
                    return;
                }

                StoreLocked(key, variantKey, prepared, entryBytes, freshUntil, staleUntil);
                stored = true;
                if (flight is not null && !flight.IsRefresh && ReferenceEquals(_inFlight.GetValueOrDefault(flight.Key), flight))
                {
                    _inFlight.Remove(flight.Key);
                }
            }

            _metrics.Stored();
            if (!request.Http.Response.HasStarted)
            {
                request.Http.Response.Headers[AppCacheRules.CacheStatusHeader] = "miss";
                if (request.Http.Response.Headers.ETag.Count == 0)
                {
                    request.Http.Response.Headers.ETag = prepared.ETag;
                }
            }
        }
        finally
        {
            if (flight is not null)
            {
                ReleaseFlightLockedIfOwned(flight, stored ? FlightOutcome.Stored : FlightOutcome.NotCacheable);
            }
        }
    }

    internal void Release(AppEdgeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (TakeFlight(request.Http) is { } flight)
        {
            ReleaseFlightLockedIfOwned(flight, FlightOutcome.NotCacheable);
        }
    }

    public AppCachePurgeOutcome Purge(AppKey key, IReadOnlyList<string>? tags, IReadOnlyList<string>? paths, string? tenant = null)
    {
        if (!AppCacheValidation.IsValidAppKey(key))
        {
            return new AppCachePurgeRejected("invalid_app", "The application key is invalid.");
        }

        if (tenant is not null && !AppCacheValidation.IsValidTenant(tenant))
        {
            return new AppCachePurgeRejected("invalid_tenant", "The tenant identifier is invalid.");
        }

        if (!AppCachePurgeWireValidation.TryNormalizeSelectors(tags, paths, _options, out var normalizedTags, out var normalizedPaths, out var error))
        {
            return new AppCachePurgeRejected("invalid_request", error!);
        }

        var purged = PurgeLocal(key, normalizedTags, normalizedPaths, tenant);
        _metrics.PurgedLocal(purged);
        Volatile.Read(ref _relay)?.EnqueuePurge(
            key,
            normalizedTags.Count > 0 ? normalizedTags : null,
            normalizedPaths.Count > 0 ? normalizedPaths : null,
            tenant);
        return new AppCachePurged(purged, normalizedTags.Count, normalizedPaths.Count);
    }

    internal int PurgeRemote(AppKey key, IReadOnlyList<string>? tags, IReadOnlyList<string>? paths, string? tenant = null)
    {
        if (!AppCacheValidation.IsValidAppKey(key))
        {
            return 0;
        }

        if (tenant is not null && !AppCacheValidation.IsValidTenant(tenant))
        {
            return 0;
        }

        if (!AppCachePurgeWireValidation.TryNormalizeSelectors(tags, paths, _options, out var normalizedTags, out var normalizedPaths, out _))
        {
            return 0;
        }

        var purged = PurgeLocal(key, normalizedTags, normalizedPaths, tenant);
        _metrics.PurgedRemote(purged);
        return purged;
    }
}
