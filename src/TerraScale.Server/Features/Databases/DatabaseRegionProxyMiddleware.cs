using TerraScale.Server.Features.Queues;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Consistency;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class DatabaseRegionProxyMiddleware(
    RequestDelegate next,
    ServerConfig config,
    SystemStore systemStore,
    RequestAuth auth,
    EdgeReadToken edgeReadToken,
    PeerDiscovery discovery,
    PeerAuth peerAuth,
    ReplicationCoordinator coordinator,
    RegionProxyClient proxyClient,
    DatabaseRouteAccess routeAccess,
    DatabaseCatchUp catchUp,
    ReplicationLatencyTracker latency,
    QueueAuthority authority,
    StrongAuthority strong)
{
    private const string EdgeTokenPrefix = EdgeReadToken.Version + ".";

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (HttpMethods.IsOptions(context.Request.Method)
            || ParsedDatabaseRouteFeature.GetOrParse(context) is not { HasDatabase: true } route
            || !CarriesAnyCredential(context.Request))
        {
            return next(context);
        }

        var databaseName = route.GetDatabaseName(context.Request)!;
        if (UserPools.PoolNames.IsPoolDatabase(databaseName))
        {
            ReadCacheHeaders.ApplyNoStore(context.Response);
            return RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "database_not_found", $"Database '{databaseName}' not found.").ExecuteAsync(context);
        }

        var cancellationToken = context.RequestAborted;
        string? projectId;
        if (route.HasProjectId)
        {
            projectId = route.GetProjectId(context.Request);
        }
        else
        {
            var projectTask = ResolveShortProjectIdAsync(context, cancellationToken);
            if (!projectTask.IsCompletedSuccessfully)
            {
                return InvokeAfterProjectTaskAsync(context, databaseName, projectTask, cancellationToken);
            }

            projectId = projectTask.Result;
        }

        return ContinueAfterProjectId(context, projectId, databaseName, cancellationToken);
    }

    private Task ContinueAfterProjectId(HttpContext context, string? projectId, string databaseName, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(projectId) || PlatformIdentity.IsProtectedDatabase(projectId, databaseName))
        {
            return next(context);
        }

        var dbTask = systemStore.GetDatabaseByNameAsync(projectId, databaseName, cancellationToken);
        if (dbTask.IsCompletedSuccessfully)
        {
            var lookup = dbTask.Result;
            if (lookup is DatabaseInfo cachedDb)
            {
                if (DatabaseReadiness.Blocks(context, cachedDb))
                {
                    return DatabaseReadiness.Conflict().ExecuteAsync(context);
                }
                if (strong.IsChanging(cachedDb) && WaitsForChange(context, cachedDb))
                {
                    return InvokeAfterChangeAsync(context, projectId, cachedDb, cancellationToken);
                }

                if (IsStrongRequest(context, cachedDb))
                {
                    return RouteStrongAsync(context, projectId, cachedDb, cancellationToken);
                }

                strong.Note(cachedDb);
                if (IsQueueRequest(context))
                {
                    if (authority.TryIsLocalCached(cachedDb, out var dbKey, out var leaseGen))
                    {
                        ReadCacheHeaders.ApplyNoStore(context.Response);
                        context.Features.Set(new LocalQueueOwner(cachedDb.ProjectId, cachedDb.Id, dbKey, LeaseGeneration: leaseGen));
                        DatabaseAccess.StashResolvedDatabase(context, cachedDb);
                        return InvokeScopedQueueAsync(context, dbKey);
                    }

                    return RouteQueueAsync(context, projectId, cachedDb, cancellationToken);
                }
                if (DatabaseRegions.AllowsRegion(cachedDb.Regions, config.Region))
                {
                    DatabaseAccess.StashResolvedDatabase(context, cachedDb);
                    return next(context);
                }

                return ProxyWrongRegionAsync(context, projectId, cachedDb, cancellationToken);
            }

            return InvokeSlowLookupResultAsync(context, projectId, databaseName, lookup, cancellationToken);
        }

        return InvokeSlowLookupAsync(context, projectId, databaseName, dbTask, cancellationToken);
    }

    private async Task InvokeAfterProjectTaskAsync(
        HttpContext context,
        string databaseName,
        ValueTask<string?> pendingProject,
        CancellationToken cancellationToken)
    {
        var projectId = await pendingProject;
        await ContinueAfterProjectId(context, projectId, databaseName, cancellationToken);
    }

    private async Task InvokeSlowLookupAsync(
        HttpContext context,
        string projectId,
        string databaseName,
        ValueTask<DatabaseLookupOutcome> pendingLookup,
        CancellationToken cancellationToken)
    {
        await InvokeSlowLookupResultAsync(context, projectId, databaseName, await pendingLookup, cancellationToken);
    }

    private async Task InvokeSlowLookupResultAsync(
        HttpContext context,
        string projectId,
        string databaseName,
        DatabaseLookupOutcome lookup,
        CancellationToken cancellationToken)
    {
        var db = await FinishLookupDatabaseAsync(context, projectId, databaseName, lookup, cancellationToken);
        if (db is null && lookup is not SystemStorageError && await routeAccess.DenialAsync(context, projectId, databaseName, null, cancellationToken) is null)
        {
            var asked = await catchUp.FindDatabaseAsync(projectId, databaseName, cancellationToken);
            if (asked is PeersUndecided undecided)
            {
                ClearLocalBillingState(context);
                await DatabaseCatchUp.Refusal(context, undecided).ExecuteAsync(context);
                return;
            }

            db = asked is DatabaseInfo elsewhere ? elsewhere : null;
        }

        if (db is null)
        {
            await next(context);
            return;
        }

        if (DatabaseReadiness.Blocks(context, db))
        {
            await DatabaseReadiness.Conflict().ExecuteAsync(context);
            return;
        }
        if (strong.IsChanging(db) && WaitsForChange(context, db))
        {
            await InvokeAfterChangeAsync(context, projectId, db, cancellationToken);
            return;
        }

        if (IsStrongRequest(context, db))
        {
            await RouteStrongAsync(context, projectId, db, cancellationToken);
            return;
        }

        if (IsQueueRequest(context))
        {
            await RouteQueueAsync(context, projectId, db, cancellationToken);
            return;
        }

        if (DatabaseRegions.AllowsRegion(db.Regions, config.Region))
        {
            DatabaseAccess.StashResolvedDatabase(context, db);
            await next(context);
            return;
        }

        await ProxyWrongRegionAsync(context, projectId, db, cancellationToken);
    }

    private static bool IsStrongRequest(HttpContext context, DatabaseInfo db) =>
        db.IsStrong && ParsedDatabaseRouteFeature.GetOrParse(context) is { HasSegmentAfterDatabase: true } && !IsRestore(context);

    private static bool IsRestore(HttpContext context) =>
        HttpMethods.IsPost(context.Request.Method)
        && string.Equals(ProjectAccessPolicy.For(context).Route, "/databases/{database}/backups/{backupId}/restore", StringComparison.Ordinal);

    private static bool WaitsForChange(HttpContext context, DatabaseInfo db) =>
        ParsedDatabaseRouteFeature.GetOrParse(context) is { HasSegmentAfterDatabase: true } route
        && !IsRestore(context)
        && (db.IsStrong || (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method) && !route.IsReadOnlyPostPath && !route.IsCountEndpoint));

    private async Task InvokeAfterChangeAsync(HttpContext context, string projectId, DatabaseInfo db, CancellationToken cancellationToken)
    {
        if (await routeAccess.DenialAsync(context, projectId, db.Name, db, cancellationToken) is { } denied)
        {
            ReadCacheHeaders.ApplyNoStore(context.Response);
            await RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message).ExecuteAsync(context);
            return;
        }

        await ResumeAfterChangeAsync(context, projectId, db, cancellationToken);
    }

    private async Task ResumeAfterChangeAsync(HttpContext context, string projectId, DatabaseInfo db, CancellationToken cancellationToken)
    {
        if (await strong.WaitForChangeAsync(db, cancellationToken))
        {
            StrongAuthority.ForgetHop(context);
            await ContinueAfterProjectId(context, projectId, db.Name, cancellationToken);
            return;
        }

        ReadCacheHeaders.ApplyNoStore(context.Response);
        ClearLocalBillingState(context);
        await StrongAuthority.Unavailable(context).ExecuteAsync(context);
    }

    private async Task RouteStrongAsync(HttpContext context, string projectId, DatabaseInfo db, CancellationToken cancellationToken)
    {
        if (await routeAccess.DenialAsync(context, projectId, db.Name, db, cancellationToken) is { } denied)
        {
            ReadCacheHeaders.ApplyNoStore(context.Response);
            await RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message).ExecuteAsync(context);
            return;
        }

        var atHome = IsQueueRequest(context) || IsSchemaChange(context) || (db.IsRegional && Databases.SchemaVersions.SchemaRolloutService.IsCatalogPending(db));
        if (db.IsRegional && !atHome && !DatabaseRegions.AllowsRegion(db.Regions, config.Region))
        {
            await ProxyWrongRegionAsync(context, projectId, db, cancellationToken);
            return;
        }

        switch (await strong.RouteAsync(context, db, cancellationToken, atHome: atHome))
        {
            case StrongForwarded:
                ClearLocalBillingState(context);
                return;
            case StrongModeChanged:
                await ResumeAfterChangeAsync(context, projectId, db, cancellationToken);
                return;
            case StrongNotServed refused:
                ClearLocalBillingState(context);
                await refused.Result.ExecuteAsync(context);
                return;
            case StrongServedHere:
                break;
        }

        DatabaseAccess.StashResolvedDatabase(context, db);
        using var scope = authority.EnterScope(db.ProjectId, db.Id);
        if (strong.DeliversQueuesHere(db))
        {
            context.Features.Set(new LocalQueueOwner(db.ProjectId, db.Id));
        }

        await next(context);
    }

    private static bool IsSchemaChange(HttpContext context)
    {
        if (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
        {
            return false;
        }

        const string collections = "/databases/{database}/collections";
        var route = ProjectAccessPolicy.For(context).Route;
        if (!route.StartsWith(collections, StringComparison.Ordinal))
        {
            return false;
        }

        return route[collections.Length..] is "" or "/bulk/create" or "/{collection}"
            || route.StartsWith(collections + "/{collection}/fields", StringComparison.Ordinal)
            || route.StartsWith(collections + "/{collection}/relations", StringComparison.Ordinal)
            || route.StartsWith(collections + "/{collection}/indexes", StringComparison.Ordinal)
            || route.StartsWith(collections + "/{collection}/description", StringComparison.Ordinal);
    }

    private static bool IsQueueRequest(HttpContext context) =>
        ProjectAccessPolicy.For(context).Route is var route
        && (route.StartsWith("/databases/{database}/queues", StringComparison.Ordinal) || route.StartsWith("/databases/{database}/topics", StringComparison.Ordinal));

    private async Task InvokeScopedQueueAsync(HttpContext context, string dbKey)
    {
        authority.NoteUse(context, dbKey);
        using var scope = authority.EnterScope(dbKey);
        await next(context);
    }

    private async Task RouteQueueAsync(HttpContext context, string projectId, DatabaseInfo db, CancellationToken cancellationToken)
    {
        ReadCacheHeaders.ApplyNoStore(context.Response);
        if (await routeAccess.DenialAsync(context, projectId, db.Name, db, cancellationToken) is { } denied)
        {
            await RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message).ExecuteAsync(context);
            return;
        }
        var readOnly = HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method);
        if (await authority.ForwardAsync(context, db, null, cancellationToken, readOnly) is { } result)
        {
            await result.ExecuteAsync(context);
            return;
        }
        DatabaseAccess.StashResolvedDatabase(context, db);
        using var scope = authority.EnterScope(db.ProjectId, db.Id);
        await next(context);
    }

    private async Task ProxyWrongRegionAsync(
        HttpContext context,
        string projectId,
        DatabaseInfo db,
        CancellationToken cancellationToken)
    {
        if (await routeAccess.DenialAsync(context, projectId, db.Name, db, cancellationToken) is { } denied)
        {
            ClearLocalBillingState(context);
            ReadCacheHeaders.ApplyNoStore(context.Response);
            await RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message).ExecuteAsync(context);
            return;
        }

        ClearLocalBillingState(context);

        var regions = db.Regions;
        if (HasHopHeader(context.Request))
        {
            await WriteUnavailableAsync(
                context,
                regions,
                "region_routing_loop",
                $"Database '{db.Name}' is hosted in region(s) [{string.Join(", ", regions)}] and could not be routed from '{config.Region}'.");
            return;
        }

        var candidates = SelectTargetPeers(discovery, regions, latency);
        if (candidates.Count == 0)
        {
            await WriteUnavailableAsync(
                context,
                regions,
                "region_unavailable",
                $"No peer is available for database '{db.Name}' in region(s): {string.Join(", ", regions)}.");
            return;
        }

        using var readBudget = proxyClient.StartReadBudget(context.Request);
        string? lastError = null;
        for (var i = 0; i < candidates.Count; i++)
        {
            var outcome = await proxyClient.ForwardAsync(context, candidates[i], regions, readBudget?.Token ?? CancellationToken.None, cancellationToken);
            switch (outcome)
            {
                case RegionProxied:
                    return;
                case RegionProxyDeferred:
                    lastError = "peer deferred request";
                    break;
                case RegionProxyTimedOut timedOut when !context.Response.HasStarted:
                    context.Response.Headers.RetryAfter = "5";
                    await WriteUnavailableAsync(
                        context,
                        regions,
                        "region_unavailable",
                        $"Peer {timedOut.Node} for database '{db.Name}' in region(s) [{string.Join(", ", regions)}] did not answer this read within {timedOut.Limit.TotalSeconds:0} s. Retry shortly.");
                    return;
                case RegionProxyTimedOut:
                    return;
                case RegionProxyTransportFailed failed:
                    lastError = failed.Reason;
                    break;
            }

            if (context.Response.HasStarted)
            {
                return;
            }

            if (readBudget is null)
            {
                await WriteUnavailableAsync(
                    context,
                    regions,
                    "region_unavailable",
                    $"Could not reach peer for database '{db.Name}' in region(s) [{string.Join(", ", regions)}]: {lastError}");
                return;
            }
        }

        await WriteUnavailableAsync(
            context,
            regions,
            "region_unavailable",
            $"Could not reach any peer for database '{db.Name}' in region(s) [{string.Join(", ", regions)}]: {lastError ?? "peer unreachable"}");
    }

    private async ValueTask<DatabaseInfo?> FinishLookupDatabaseAsync(
        HttpContext context,
        string projectId,
        string databaseName,
        DatabaseLookupOutcome lookup,
        CancellationToken cancellationToken)
    {
        if (lookup is DatabaseInfo found)
        {
            return found;
        }

        if (lookup is SystemStorageError)
        {
            return null;
        }

        if (HasHopHeader(context.Request)
            && peerAuth.Verify(context) is PeerAuthorized
            && context.Request.Headers[PeerAuth.NodeHeaderName].ToString() is { Length: > 0 } fromNode
            && await coordinator.PullSystemFromPeerAsync(fromNode, cancellationToken))
        {
            var retried = await systemStore.GetDatabaseByNameAsync(projectId, databaseName, cancellationToken);
            return retried switch
            {
                DatabaseInfo synced => synced,
                SystemNotFound => null,
                SystemStorageError => null,
            };
        }

        if (context.Request.Headers.TryGetValue(ReplicationBookmarkMiddleware.BookmarkHeader, out var bookmarkValues)
            && bookmarkValues.Count > 0)
        {
            var raw = bookmarkValues.Count == 1 ? bookmarkValues[0] : bookmarkValues.ToString();
            if (raw is { Length: > 0 }
                && CausalBookmark.TryParse(raw, out var bookmark)
                && coordinator.ShouldWaitForBookmark(SystemStore.SystemDb, bookmark))
            {
                var waited = await coordinator.WaitForBookmarkAsync(SystemStore.SystemDb, bookmark, cancellationToken);
                if (waited is BookmarkReached)
                {
                    auth.ForgetUnknownCaller(context);
                    var retried = await systemStore.GetDatabaseByNameAsync(projectId, databaseName, cancellationToken);
                    return retried switch
                    {
                        DatabaseInfo synced => synced,
                        SystemNotFound => null,
                        SystemStorageError => null,
                    };
                }
            }
        }

        return null;
    }

    private ValueTask<string?> ResolveShortProjectIdAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (edgeReadToken.IsConfigured
            && ParsedDatabaseRouteFeature.IsEligibleEdgeRead(context)
            && RequestAuth.TryExtractBearerTokenWithPrefix(context, EdgeTokenPrefix, out var bearer)
            && edgeReadToken.VerifyRead(context, bearer, null) is EdgeReadTokenClaims claims)
        {
            return ValueTask.FromResult<string?>(claims.ProjectId);
        }

        var callerTask = auth.ResolveCallerAsync(context, cancellationToken);
        return callerTask.IsCompletedSuccessfully
            ? ValueTask.FromResult(ProjectIdForCaller(callerTask.Result))
            : FinishResolveShortProjectIdAsync(callerTask);
    }

    private static async ValueTask<string?> FinishResolveShortProjectIdAsync(ValueTask<CallerIdentity> pendingCaller) =>
        ProjectIdForCaller(await pendingCaller);

    private static string? ProjectIdForCaller(CallerIdentity caller) =>
        caller switch
        {
            AuthenticatedApiKey key => key.ProjectId,
            AuthenticatedUser => null,
            UnauthorizedCaller => null,
        };

    internal static void ClearLocalBillingState(HttpContext context)
    {
        RequestAuth.ClearAuthorizedProject(context);
        var route = context.Features.Get<ParsedDatabaseRouteFeature>();
        if (context.Features.Get<OperationAllowance>() is { } allowance)
        {
            context.Features.Set<OperationAllowance>(null);
            if (route is null || !route.IsBatchWrite)
            {
                allowance.Release(1);
            }
        }
    }

    internal static List<PeerDescriptor> SelectTargetPeers(
        PeerDiscovery discovery,
        IReadOnlyList<string> regions,
        ReplicationLatencyTracker? latency = null)
    {
        var peers = discovery.GetPeers();
        var reachable = new List<PeerDescriptor>();
        List<PeerDescriptor>? fallback = null;
        for (var i = 0; i < peers.Count; i++)
        {
            if (!DatabaseRegions.AllowsRegion(regions, peers[i].Region))
            {
                continue;
            }

            if (discovery.IsReachable(peers[i].Node))
            {
                reachable.Add(peers[i]);
            }
            else
            {
                fallback ??= [];
                fallback.Add(peers[i]);
            }
        }

        if (reachable.Count > 1)
        {
            SortByTransportRtt(reachable, latency);
        }

        if (fallback is not null)
        {
            reachable.AddRange(fallback);
        }

        return reachable;
    }

    private static void SortByTransportRtt(List<PeerDescriptor> peers, ReplicationLatencyTracker? latency)
    {
        Dictionary<string, double>? rttByRegion = null;
        if (latency is not null)
        {
            rttByRegion = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < peers.Count; i++)
            {
                var region = peers[i].Region;
                if (!rttByRegion.ContainsKey(region))
                {
                    var p50 = latency.Lag(region)?.Transport?.RoundTripP50Ms;
                    rttByRegion[region] = p50 is { } value && double.IsFinite(value)
                        ? value
                        : double.PositiveInfinity;
                }
            }
        }

        peers.Sort((a, b) =>
        {
            var rttA = rttByRegion is not null && rttByRegion.TryGetValue(a.Region, out var va) ? va : double.PositiveInfinity;
            var rttB = rttByRegion is not null && rttByRegion.TryGetValue(b.Region, out var vb) ? vb : double.PositiveInfinity;
            var cmp = rttA.CompareTo(rttB);
            return cmp != 0 ? cmp : string.CompareOrdinal(a.Node, b.Node);
        });
    }

    private static Task WriteUnavailableAsync(HttpContext context, IReadOnlyList<string> regions, string code, string message)
    {
        context.Response.Headers[DatabaseRegions.RegionsHeader] = DatabaseRegions.FormatHeader(regions);
        context.Response.Headers.RetryAfter = "5";
        if (string.Equals(code, "region_unavailable", StringComparison.Ordinal))
        {
            context.Response.Headers[DatabaseRegions.RegionUnavailableHeader] = "1";
        }

        context.Response.Headers.CacheControl = "private, no-store";
        return RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, code, message).ExecuteAsync(context);
    }

    internal static bool HasHopHeader(HttpRequest request) =>
        request.Headers.TryGetValue(DatabaseRegions.RegionHopHeader, out var values)
        && values.Count > 0
        && !string.IsNullOrWhiteSpace(values.Count == 1 ? values[0] : values.ToString());

    private static bool CarriesAnyCredential(HttpRequest request) =>
        ReplicationBookmarkMiddleware.CarriesCredentials(request)
        || (request.Headers.TryGetValue(ReadCacheHeaders.EdgeAuthHeader, out var edge) && edge.Count > 0);
}
