using System.Buffers;
using TerraScale.Engine.Replication;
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

    private static readonly PathString InternalPrefix = new("/internal");

    private static readonly SearchValues<char> KeySegmentChars =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_-");

    private readonly record struct DatabaseRouteTarget(string? ProjectId, string DatabaseName);

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (HttpMethods.IsOptions(context.Request.Method)
            || context.Request.Path.StartsWithSegments(InternalPrefix)
            || TryParseDatabaseRoute(context.Request.Path) is not { } target
            || !CarriesAnyCredential(context.Request))
        {
            await next(context);
            return;
        }

        var cancellationToken = context.RequestAborted;
        var projectId = target.ProjectId ?? await ResolveShortProjectIdAsync(context, cancellationToken);
        if (string.IsNullOrEmpty(projectId) || PlatformIdentity.IsSystemDatabase(projectId, target.DatabaseName))
        {
            await next(context);
            return;
        }

        var db = await LookupDatabaseAsync(context, projectId, target.DatabaseName, cancellationToken);
        if (db is null || DatabaseRegions.AllowsRegion(db.Regions, config.Region))
        {
            await next(context);
            return;
        }

        if (await AuthorizeForWrongRegionAsync(context, projectId, cancellationToken) is { } denied)
        {
            ReadCacheHeaders.ApplyNoStore(context.Response);
            await RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message).ExecuteAsync(context);
            return;
        }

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

        var retryableWithoutBody = !RegionProxyClient.HasRequestBody(context.Request);
        string? lastError = null;
        for (var i = 0; i < candidates.Count; i++)
        {
            var outcome = await proxyClient.ForwardAsync(context, candidates[i], regions, cancellationToken);
            switch (outcome)
            {
                case RegionProxied:
                    return;
                case RegionProxyTransportFailed failed:
                    lastError = failed.Reason;
                    if (!retryableWithoutBody || context.Response.HasStarted)
                    {
                        if (!context.Response.HasStarted)
                        {
                            await WriteUnavailableAsync(
                                context,
                                regions,
                                "region_unavailable",
                                $"Could not reach peer for database '{db.Name}' in region(s) [{string.Join(", ", regions)}]: {lastError}");
                        }

                        return;
                    }
                    break;
            }
        }

        await WriteUnavailableAsync(
            context,
            regions,
            "region_unavailable",
            $"Could not reach any peer for database '{db.Name}' in region(s) [{string.Join(", ", regions)}]: {lastError ?? "peer unreachable"}");
    }

    private async ValueTask<DatabaseInfo?> LookupDatabaseAsync(
        HttpContext context,
        string projectId,
        string databaseName,
        CancellationToken cancellationToken)
    {
        var lookup = await systemStore.GetDatabaseByNameAsync(projectId, databaseName, cancellationToken);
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
            && bookmarkValues.Count > 0
            && bookmarkValues.ToString() is { Length: > 0 } raw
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

        return null;
    }

    private async ValueTask<string?> ResolveShortProjectIdAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (edgeReadToken.IsConfigured
            && context.Request.Headers.TryGetValue(ReadCacheHeaders.EdgeAuthHeader, out var edgeAuthValues)
            && edgeAuthValues.Count == 1
            && edgeReadToken.VerifyEdgeAuth(edgeAuthValues[0], string.Empty, context.Request.Path.Value ?? string.Empty) is EdgeAuthVerified verified)
        {
            return verified.ProjectId;
        }

        if (edgeReadToken.IsConfigured
            && RequestAuth.ExtractBearerToken(context) is { } bearer
            && bearer.StartsWith(EdgeTokenPrefix, StringComparison.Ordinal)
            && edgeReadToken.VerifyToken(bearer, null, EdgeReadToken.ReadScope) is EdgeReadTokenClaims claims)
        {
            return claims.ProjectId;
        }

        var caller = await auth.ResolveCallerAsync(context, cancellationToken);
        return caller switch
        {
            AuthenticatedApiKey key => key.ProjectId,
            AuthenticatedUser => null,
            UnauthorizedCaller => null,
        };
    }

    private async ValueTask<AccessDenied?> AuthorizeForWrongRegionAsync(
        HttpContext context,
        string projectId,
        CancellationToken cancellationToken)
    {
        if (edgeReadToken.IsConfigured
            && context.Request.Headers.TryGetValue(ReadCacheHeaders.EdgeAuthHeader, out var edgeAuthValues)
            && edgeAuthValues.Count > 0)
        {
            if (edgeAuthValues.Count != 1)
            {
                return new AccessDenied(StatusCodes.Status401Unauthorized, new ApiError("malformed_edge_auth", "Edge auth header is malformed."));
            }

            return edgeReadToken.VerifyEdgeAuth(edgeAuthValues[0], projectId, context.Request.Path.Value ?? string.Empty) switch
            {
                EdgeAuthVerified => null,
                EdgeAuthInvalid invalid => new AccessDenied(StatusCodes.Status401Unauthorized, new ApiError(invalid.Code, invalid.Reason)),
            };
        }

        if (edgeReadToken.IsConfigured
            && RequestAuth.ExtractBearerToken(context) is { } bearer
            && bearer.StartsWith(EdgeTokenPrefix, StringComparison.Ordinal))
        {
            return edgeReadToken.VerifyToken(bearer, projectId, EdgeReadToken.ReadScope) switch
            {
                EdgeReadTokenClaims => null,
                EdgeReadTokenInvalid invalid => new AccessDenied(
                    invalid.Code is "project_mismatch" or "insufficient_scope"
                        ? StatusCodes.Status403Forbidden
                        : StatusCodes.Status401Unauthorized,
                    new ApiError(invalid.Code, invalid.Reason)),
            };
        }

        var access = await auth.AuthorizeProjectAsync(context, projectId, cancellationToken);
        return access switch
        {
            AuthorizedProjectAccess => null,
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
        && !string.IsNullOrWhiteSpace(values.ToString());

    private static bool CarriesAnyCredential(HttpRequest request) =>
        ReplicationBookmarkMiddleware.CarriesCredentials(request)
        || (request.Headers.TryGetValue(ReadCacheHeaders.EdgeAuthHeader, out var edge) && edge.Count > 0);

    private static DatabaseRouteTarget? TryParseDatabaseRoute(PathString path)
    {
        var value = path.Value;
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        var remaining = value.AsSpan();
        var seg0 = NextSegment(ref remaining);
        if (seg0.Equals("databases", StringComparison.OrdinalIgnoreCase))
        {
            var seg1 = NextSegment(ref remaining);
            return IsKeySegment(seg1) ? new DatabaseRouteTarget(null, seg1.ToString()) : null;
        }

        if (!seg0.Equals("projects", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var seg1Project = NextSegment(ref remaining);
        var seg2Databases = NextSegment(ref remaining);
        var seg3Db = NextSegment(ref remaining);
        return seg2Databases.Equals("databases", StringComparison.OrdinalIgnoreCase)
            && IsKeySegment(seg1Project)
            && IsKeySegment(seg3Db)
            ? new DatabaseRouteTarget(seg1Project.ToString(), seg3Db.ToString())
            : null;
    }

    private static ReadOnlySpan<char> NextSegment(ref ReadOnlySpan<char> remaining)
    {
        while (!remaining.IsEmpty && remaining[0] == '/')
        {
            remaining = remaining[1..];
        }

        if (remaining.IsEmpty)
        {
            return [];
        }

        var slash = remaining.IndexOf('/');
        if (slash < 0)
        {
            var last = remaining;
            remaining = [];
            return last;
        }

        var segment = remaining[..slash];
        remaining = remaining[(slash + 1)..];
        return segment;
    }

    private static bool IsKeySegment(ReadOnlySpan<char> segment) =>
        segment.Length is > 0 and <= 128
        && segment.IndexOfAnyExcept(KeySegmentChars) < 0;
}
