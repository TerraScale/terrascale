using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Billing;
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
    RegionProxyClient proxyClient)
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
        if (db is null)
        {
            await next(context);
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

    private async Task ProxyWrongRegionAsync(
        HttpContext context,
        string projectId,
        DatabaseInfo db,
        CancellationToken cancellationToken)
    {
        if (await AuthorizeForWrongRegionAsync(context, projectId, db, cancellationToken) is { } denied)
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

        var candidates = SelectTargetPeers(regions);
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
                    RequestAuth.InvalidateCallerCache(context);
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
            && edgeReadToken.VerifyToken(bearer, null, EdgeReadToken.ReadScope) is EdgeReadTokenClaims claims)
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

    private async ValueTask<AccessDenied?> AuthorizeForWrongRegionAsync(
        HttpContext context,
        string projectId,
        DatabaseInfo db,
        CancellationToken cancellationToken)
    {
        var tenantBound = db.Tenant is not null;
        if (edgeReadToken.IsConfigured && ParsedDatabaseRouteFeature.IsEligibleEdgeRead(context))
        {
            if (context.Request.Headers.TryGetValue(ReadCacheHeaders.EdgeAuthHeader, out var edgeAuthValues)
                && edgeAuthValues.Count > 0)
            {
                if (edgeAuthValues.Count != 1)
                {
                    return new AccessDenied(StatusCodes.Status401Unauthorized, new ApiError("malformed_edge_auth", "Edge auth header is malformed."));
                }

                return edgeReadToken.VerifyEdgeAuth(edgeAuthValues[0], projectId, EdgeReadToken.RawRequestPath(context)) switch
                {
                    EdgeAuthVerified when tenantBound => RequestAuth.TenantDatabaseHidden(db.Name),
                    EdgeAuthVerified => null,
                    EdgeAuthInvalid invalid => new AccessDenied(StatusCodes.Status401Unauthorized, new ApiError(invalid.Code, invalid.Reason)),
                };
            }

            if (RequestAuth.TryExtractBearerTokenWithPrefix(context, EdgeTokenPrefix, out var bearer))
            {
                return edgeReadToken.VerifyToken(bearer, projectId, EdgeReadToken.ReadScope) switch
                {
                    EdgeReadTokenClaims when tenantBound => RequestAuth.TenantDatabaseHidden(db.Name),
                    EdgeReadTokenClaims => null,
                    EdgeReadTokenInvalid invalid => new AccessDenied(
                        invalid.Code is "project_mismatch" or "insufficient_scope"
                            ? StatusCodes.Status403Forbidden
                            : StatusCodes.Status401Unauthorized,
                        new ApiError(invalid.Code, invalid.Reason)),
                };
            }
        }

        var access = await auth.DecideProjectAccessAsync(context, projectId, cancellationToken);
        return access switch
        {
            AuthorizedProjectAccess granted when tenantBound => await AuthorizeTenantForWrongRegionAsync(context, granted.Project, db, cancellationToken),
            AuthorizedProjectAccess => await auth.ProjectDatabaseDenialAsync(context, db.Name, cancellationToken),
            AccessDenied denied => denied,
        };
    }

    private static void ClearLocalBillingState(HttpContext context)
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

    private async ValueTask<AccessDenied?> AuthorizeTenantForWrongRegionAsync(
        HttpContext context,
        ProjectInfo project,
        DatabaseInfo db,
        CancellationToken cancellationToken)
    {
        var tenant = await auth.AuthorizeTenantDatabaseAsync(context, project, db, cancellationToken);
        return tenant switch
        {
            TenantAccessGranted => null,
            AccessDenied denied => denied,
        };
    }

    private List<PeerDescriptor> SelectTargetPeers(IReadOnlyList<string> regions)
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

        if (fallback is not null)
        {
            reachable.AddRange(fallback);
        }

        return reachable;
    }

    private static Task WriteUnavailableAsync(HttpContext context, IReadOnlyList<string> regions, string code, string message)
    {
        context.Response.Headers[DatabaseRegions.RegionsHeader] = DatabaseRegions.FormatHeader(regions);
        context.Response.Headers.CacheControl = "private, no-store";
        return RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, code, message).ExecuteAsync(context);
    }

    private static bool HasHopHeader(HttpRequest request) =>
        request.Headers.TryGetValue(DatabaseRegions.RegionHopHeader, out var values)
        && values.Count > 0
        && !string.IsNullOrWhiteSpace(values.Count == 1 ? values[0] : values.ToString());

    private static bool CarriesAnyCredential(HttpRequest request) =>
        ReplicationBookmarkMiddleware.CarriesCredentials(request)
        || (request.Headers.TryGetValue(ReadCacheHeaders.EdgeAuthHeader, out var edge) && edge.Count > 0);
}
