using System.Buffers;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Features.Memory;
using TerraScale.Server.Infrastructure;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Features.Replication;

public sealed class ReplicationBookmarkMiddleware(
    RequestDelegate next,
    ReplicationCoordinator coordinator,
    RequestAuth auth,
    UnreplicatedWaitLimiter limiter,
    EdgeReadToken edgeReadToken,
    DatabaseMemoryGuard memory)
{
    public const string BookmarkHeader = "X-TerraScale-Bookmark";
    public const string BookmarkStatusHeader = "X-TerraScale-Bookmark-Status";
    public const string CatchingUpCode = "replication_catching_up";
    public const string UnavailableCode = "replication_unavailable";
    public const string DataMissingCode = "database_data_missing";
    public const string ReplicationStatusHeader = "X-TerraScale-Replication-Status";

    private static readonly PathString InternalPrefix = new("/internal/replication");

    private const string SessionTokenPrefix = "ts_sess_";
    private const string ApiKeyTokenPrefix = "ts_key_";
    private const string EdgeTokenPrefix = EdgeReadToken.Version + ".";
    private const int TokenSecretLength = 64;

    private static readonly SearchValues<char> TokenSecretChars = SearchValues.Create("0123456789abcdef");

    private static readonly SearchValues<char> KeySegmentChars =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_-");

    private enum BookmarkHeaderState : byte
    {
        Absent,
        Valid,
        Malformed,
    }

    private sealed class BookmarkResponseState(HttpContext context, CommitBookmarkSlot slot, string? targetDatabase, string? shortDatabase)
    {
        public HttpContext Context { get; } = context;
        public CommitBookmarkSlot Slot { get; } = slot;
        public string? TargetDatabase { get; } = targetDatabase;
        public string? ShortDatabase { get; } = shortDatabase;
    }

    private static readonly Func<object, Task> WriteBookmarkOnStarting = static state =>
    {
        var s = (BookmarkResponseState)state;
        var responseTarget = s.TargetDatabase ?? StampedShortTarget(s.Context, s.ShortDatabase);
        var written = responseTarget is not null
            ? s.Slot.ResolveForResponse(responseTarget, s.Context.Response.StatusCode)
            : s.ShortDatabase is not null
                ? s.Slot.ResolveLatestForResponse(s.Context.Response.StatusCode)
                : s.Slot.ResolveForResponse(SystemStore.SystemDb, s.Context.Response.StatusCode);
        if (written is { } resolved)
        {
            s.Context.Response.Headers[BookmarkHeader] = resolved.Format();
        }

        if (AuthHttp.IssuedSession(s.Context) && s.Slot.Resolve(SystemStore.SystemDb) is { } signedIn)
        {
            DashboardCookies.SetBookmark(s.Context, SystemStore.SystemDb, signedIn.Format());
        }

        return Task.CompletedTask;
    };

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Request.Path.StartsWithSegments(InternalPrefix))
        {
            return next(context);
        }

        var bookmarkState = ParseBookmarkHeader(context.Request, out var bookmark);
        if (bookmarkState == BookmarkHeaderState.Malformed)
        {
            return RequestAuth.ErrorResult(
                StatusCodes.Status400BadRequest,
                "invalid_bookmark",
                "The X-TerraScale-Bookmark header is malformed.").ExecuteAsync(context);
        }

        var hasBookmarkHeader = bookmarkState == BookmarkHeaderState.Valid;
        var parsedRoute = ParsedDatabaseRouteFeature.GetOrParse(context);
        ResolveRouteDatabase(context.Request, parsedRoute, out var shortDatabase, out var targetDatabase);
        if (shortDatabase is not null)
        {
            var shortTask = ResolveShortTargetAsync(context, shortDatabase, context.RequestAborted);
            if (!shortTask.IsCompletedSuccessfully)
            {
                return InvokeSlowFromShortAsync(context, shortDatabase, shortTask, bookmark, hasBookmarkHeader);
            }

            targetDatabase = shortTask.Result;
        }

        if (targetDatabase is not null && memory.Refuses(targetDatabase, context.Request))
        {
            return InvokeRefusedAsync(context);
        }

        if (hasBookmarkHeader
            && CarriesCredentials(context.Request)
            && ((targetDatabase is not null && coordinator.ShouldWaitForBookmark(targetDatabase, bookmark))
                || (targetDatabase is null && shortDatabase is not null)))
        {
            return InvokeSlowAfterTargetAsync(context, shortDatabase, targetDatabase, bookmark, hasBookmarkHeader, waitForBookmark: true);
        }

        var isReadOnly = IsReadOnlyRequest(context.Request, parsedRoute);
        if (targetDatabase is { } gated)
        {
            switch (coordinator.CheckReadGate(gated))
            {
                case GateOpen:
                    break;
                case GateStale:
                    if (isReadOnly)
                    {
                        MarkBehind(context);
                    }
                    break;
                case GateCatchingUp:
                case GateUnavailable:
                case GateMissing:
                    return InvokeSlowAfterTargetAsync(context, shortDatabase, targetDatabase, default, hasBookmarkHeader, waitForBookmark: false);
            }
        }

        if ((isReadOnly && !AuthHttp.SignsInOnGet(context.Request)) || IsSelfStampedDocumentWriteRoute(context.Request, parsedRoute))
        {
            return next(context);
        }

        return InvokeWithCommitScope(context, targetDatabase, shortDatabase);
    }

    private async Task InvokeRefusedAsync(HttpContext context)
    {
        if (CarriesCredentials(context.Request) && await IsAuthorizedForAsync(context, context.Request.Path, context.RequestAborted))
        {
            await DatabaseMemoryGuard.RefuseAsync(context);
            return;
        }

        await next(context);
    }

    private async Task InvokeSlowFromShortAsync(
        HttpContext context,
        string shortDatabase,
        ValueTask<string?> pendingShort,
        CausalBookmark bookmark,
        bool hasBookmarkHeader)
    {
        var targetDatabase = await pendingShort;
        if (targetDatabase is not null && memory.Refuses(targetDatabase, context.Request))
        {
            await InvokeRefusedAsync(context);
            return;
        }

        var waitForBookmark = hasBookmarkHeader && CarriesCredentials(context.Request);
        await InvokeSlowAfterTargetAsync(context, shortDatabase, targetDatabase, bookmark, hasBookmarkHeader, waitForBookmark);
    }

    private async Task InvokeSlowAfterTargetAsync(
        HttpContext context,
        string? shortDatabase,
        string? targetDatabase,
        CausalBookmark bookmark,
        bool hasBookmarkHeader,
        bool waitForBookmark)
    {
        if (waitForBookmark)
        {
            if (targetDatabase is not null && coordinator.ShouldWaitForBookmark(targetDatabase, bookmark))
            {
                await WaitAdmittedAsync(context, targetDatabase, bookmark, context.RequestAborted);
            }
            else if (targetDatabase is null && shortDatabase is not null)
            {
                targetDatabase = await CatchUpShortRouteAsync(context, shortDatabase, bookmark, context.RequestAborted);
            }
        }

        var parsedRoute = ParsedDatabaseRouteFeature.GetOrParse(context);
        var isReadOnly = IsReadOnlyRequest(context.Request, parsedRoute);
        if (targetDatabase is { } gated && await RefusedByReadGateAsync(context, gated, shortDatabase, isReadOnly, context.RequestAborted))
        {
            return;
        }

        if ((isReadOnly && !AuthHttp.SignsInOnGet(context.Request)) || IsSelfStampedDocumentWriteRoute(context.Request, parsedRoute))
        {
            await next(context);
            return;
        }

        await InvokeWithCommitScope(context, targetDatabase, shortDatabase);
    }

    private Task InvokeWithCommitScope(HttpContext context, string? targetDatabase, string? shortDatabase)
    {
        var slot = coordinator.BeginCommitScope();
        context.Response.OnStarting(WriteBookmarkOnStarting, new BookmarkResponseState(context, slot, targetDatabase, shortDatabase));
        return next(context);
    }

    private static BookmarkHeaderState ParseBookmarkHeader(HttpRequest request, out CausalBookmark bookmark)
    {
        if (!request.Headers.TryGetValue(BookmarkHeader, out var bookmarkHeader) || bookmarkHeader.Count == 0)
        {
            bookmark = default;
            return BookmarkHeaderState.Absent;
        }

        var raw = bookmarkHeader.Count == 1 ? bookmarkHeader[0] : bookmarkHeader.ToString();
        if (string.IsNullOrEmpty(raw))
        {
            bookmark = default;
            return BookmarkHeaderState.Absent;
        }

        if (CausalBookmark.TryParse(raw, out bookmark))
        {
            return BookmarkHeaderState.Valid;
        }

        bookmark = default;
        return BookmarkHeaderState.Malformed;
    }

    private async ValueTask<bool> MayTriggerFirstAccessAsync(HttpContext context, string? shortDatabase, CancellationToken cancellationToken) =>
        shortDatabase is not null
        || (CarriesCredentials(context.Request) && await IsAuthorizedForAsync(context, context.Request.Path, cancellationToken));

    private ValueTask<bool> RefusedByReadGateAsync(HttpContext context, string databaseKey, string? shortDatabase, bool isReadOnly, CancellationToken cancellationToken) =>
        coordinator.CheckReadGate(databaseKey) switch
        {
            GateOpen => ValueTask.FromResult(false),
            GateCatchingUp => CatchUpIfAuthorizedAsync(context, databaseKey, shortDatabase, isReadOnly, cancellationToken),
            GateStale => ValueTask.FromResult(MarkBehindIfRead(context, isReadOnly)),
            GateUnavailable => RefuseIfAuthorizedAsync(context, new GateUnavailable(databaseKey), shortDatabase, isReadOnly, cancellationToken),
            GateMissing => RefuseIfAuthorizedAsync(context, new GateMissing(databaseKey), shortDatabase, isReadOnly, cancellationToken),
        };

    private async ValueTask<bool> CatchUpIfAuthorizedAsync(HttpContext context, string databaseKey, string? shortDatabase, bool isReadOnly, CancellationToken cancellationToken) =>
        await MayTriggerFirstAccessAsync(context, shortDatabase, cancellationToken)
        && await ApplyGateAsync(context, await coordinator.PassReadGateAsync(databaseKey, cancellationToken), isReadOnly);

    private async ValueTask<bool> RefuseIfAuthorizedAsync(HttpContext context, ReadGateOutcome gate, string? shortDatabase, bool isReadOnly, CancellationToken cancellationToken) =>
        await MayTriggerFirstAccessAsync(context, shortDatabase, cancellationToken) && await ApplyGateAsync(context, gate, isReadOnly);

    private ValueTask<bool> ApplyGateAsync(HttpContext context, ReadGateOutcome gate, bool isReadOnly) =>
        gate switch
        {
            GateUnavailable or GateMissing when ReachesBackups(context, gate) => ValueTask.FromResult(false),
            GateOpen => ValueTask.FromResult(false),
            GateStale => ValueTask.FromResult(MarkBehindIfRead(context, isReadOnly)),
            GateCatchingUp => RefuseAsync(context, CatchingUpCode, "This node is still catching up on this database from its peers; retry shortly."),
            GateUnavailable => RefuseAsync(context, UnavailableCode, "This node holds no copy of this database yet and has not heard from every peer whether one exists; retry shortly."),
            GateMissing => RefuseMissingAsync(context),
        };

    private bool ReachesBackups(HttpContext context, ReadGateOutcome gate)
    {
        var rest = ParsedDatabaseRouteFeature.GetOrParse(context) is { } route ? route.AfterDatabase.Trim('/') : [];
        return rest.Equals("backups", StringComparison.OrdinalIgnoreCase)
            ? HttpMethods.IsGet(context.Request.Method)
            : rest.StartsWith("backups/", StringComparison.OrdinalIgnoreCase)
                && gate switch
                {
                    GateUnavailable { DatabaseKey: var databaseKey } => !coordinator.IsUnfinished(databaseKey) && coordinator.StartupFailure is null,
                    GateMissing => true,
                    GateOpen or GateStale or GateCatchingUp => false,
                };
    }

    private static async ValueTask<bool> RefuseMissingAsync(HttpContext context)
    {
        ReadCacheHeaders.ApplyNoStore(context.Response);
        await RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, DataMissingCode, ReplicationCoordinator.DataMissingMessage).ExecuteAsync(context);
        return true;
    }

    private static bool MarkBehindIfRead(HttpContext context, bool isReadOnly)
    {
        if (isReadOnly)
        {
            MarkBehind(context);
        }

        return false;
    }

    private static bool MarkBehind(HttpContext context)
    {
        context.Response.Headers[ReplicationStatusHeader] = "behind";
        return false;
    }

    private static bool IsSelfStampedDocumentWriteRoute(HttpRequest request, ParsedDatabaseRouteFeature? route)
    {
        if (route is null)
        {
            return false;
        }

        var method = request.Method;
        if (HttpMethods.IsPost(method))
        {
            return route.IsDocumentCollectionRoute;
        }

        return route.IsDocumentItemRoute
            && (HttpMethods.IsPatch(method) || HttpMethods.IsPut(method) || HttpMethods.IsDelete(method));
    }

    private static async ValueTask<bool> RefuseAsync(HttpContext context, string code, string message)
    {
        context.Response.Headers.RetryAfter = "1";
        await RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, code, message).ExecuteAsync(context);
        return true;
    }

    private static bool IsReadOnlyRequest(HttpRequest request, ParsedDatabaseRouteFeature? route = null)
    {
        var method = request.Method;
        if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method))
        {
            return true;
        }

        if (!HttpMethods.IsPost(method))
        {
            return false;
        }

        if (route is not null)
        {
            return route.IsReadOnlyPostPath;
        }

        var path = (request.Path.Value ?? string.Empty).AsSpan().TrimEnd('/');
        return path.EndsWith("/query", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/search", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/vector-search", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/aggregate", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/live", StringComparison.OrdinalIgnoreCase);
    }

    private async ValueTask WaitAdmittedAsync(HttpContext context, string targetDatabase, CausalBookmark bookmark, CancellationToken cancellationToken)
    {
        var admission = await AdmitWaitAsync(context, targetDatabase, bookmark, cancellationToken);
        using (admission.Slot)
        {
            if (admission.Admitted)
            {
                var reached = await WaitAndReportAsync(context, targetDatabase, bookmark, cancellationToken);
                if (admission.UnknownCaller && !reached)
                {
                    RequestAuth.InvalidateCallerCache(context);
                }
                else if (admission.UnknownCaller)
                {
                    auth.ForgetUnknownCaller(context);
                    if (await IsAuthorizedForAsync(context, context.Request.Path, cancellationToken))
                    {
                        admission.Slot?.Refund();
                    }
                }
            }
        }
    }

    private async ValueTask<bool> WaitAndReportAsync(
        HttpContext context,
        string targetDatabase,
        CausalBookmark bookmark,
        CancellationToken cancellationToken)
    {
        var waited = await coordinator.WaitForBookmarkAsync(targetDatabase, bookmark, cancellationToken);
        context.Response.Headers[BookmarkStatusHeader] = waited switch
        {
            BookmarkReached => "reached",
            BookmarkTimedOut => "timeout",
            StorageFailure => "error",
        };
        return waited is BookmarkReached;
    }

    private ValueTask<string?> ResolveShortTargetAsync(HttpContext context, string database, CancellationToken cancellationToken)
    {
        if (!CarriesCredentials(context.Request))
        {
            return ValueTask.FromResult<string?>(null);
        }

        if (ParsedDatabaseRouteFeature.IsEligibleEdgeRead(context)
            && RequestAuth.ExtractToken(context) is { } bearer
            && bearer.StartsWith(EdgeTokenPrefix, StringComparison.Ordinal)
            && edgeReadToken.VerifyRead(context, bearer, null) is EdgeReadTokenClaims claims)
        {
            return ValueTask.FromResult<string?>(SystemStore.ResolveEngineKey(claims.ProjectId, database));
        }

        var callerTask = auth.ResolveCallerAsync(context, cancellationToken);
        return callerTask.IsCompletedSuccessfully
            ? ValueTask.FromResult(ResolveShortTargetForCaller(callerTask.Result, database))
            : FinishResolveShortTargetAsync(callerTask, database);
    }

    private static async ValueTask<string?> FinishResolveShortTargetAsync(ValueTask<CallerIdentity> pendingCaller, string database) =>
        ResolveShortTargetForCaller(await pendingCaller, database);

    private static string? ResolveShortTargetForCaller(CallerIdentity caller, string database) =>
        caller switch
        {
            AuthenticatedApiKey key => SystemStore.ResolveEngineKey(key.ProjectId, database),
            AuthenticatedUser => null,
            UnauthorizedCaller => null,
        };

    private async ValueTask<string?> CatchUpShortRouteAsync(
        HttpContext context,
        string database,
        CausalBookmark bookmark,
        CancellationToken cancellationToken)
    {
        if (!IsWellFormedToken(RequestAuth.ExtractToken(context))
            || await auth.ResolveCallerAsync(context, cancellationToken) is not UnauthorizedCaller
            || !coordinator.AdmitsUnreplicatedCaller(bookmark))
        {
            return null;
        }

        using var slot = limiter.TryEnter(context.Connection.RemoteIpAddress);
        if (slot is null)
        {
            context.Response.Headers[BookmarkStatusHeader] = "throttled";
            return null;
        }

        var systemCaughtUp = await coordinator.WaitForBookmarkAsync(SystemStore.SystemDb, bookmark, cancellationToken) switch
        {
            BookmarkReached => true,
            BookmarkTimedOut => false,
            StorageFailure => false,
        };
        if (!systemCaughtUp)
        {
            return null;
        }

        auth.ForgetUnknownCaller(context);
        if (await ResolveShortTargetAsync(context, database, cancellationToken) is not { } target)
        {
            return null;
        }

        slot.Refund();

        if (coordinator.ShouldWaitForBookmark(target, bookmark))
        {
            await WaitAndReportAsync(context, target, bookmark, cancellationToken);
        }

        return target;
    }

    private static string? StampedShortTarget(HttpContext context, string? shortDatabase) =>
        shortDatabase is not null
        && RequestAuth.GetAuthorizedProject(context) is { } projectId
        && RequestAuth.GetAuthorizedDatabase(context) is { } database
        && string.Equals(database, shortDatabase, StringComparison.Ordinal)
            ? SystemStore.ResolveEngineKey(projectId, database)
            : null;

    private readonly record struct WaitAdmission(bool Admitted, UnreplicatedWait? Slot, bool UnknownCaller = false)
    {
        public static WaitAdmission Denied => new(false, null, false);
    }

    private async ValueTask<WaitAdmission> AdmitWaitAsync(
        HttpContext context,
        string targetDatabase,
        CausalBookmark bookmark,
        CancellationToken cancellationToken)
    {
        var token = RequestAuth.ExtractToken(context);
        if (token is not null && token.StartsWith(EdgeTokenPrefix, StringComparison.Ordinal))
        {
            if (!ParsedDatabaseRouteFeature.IsEligibleEdgeRead(context))
            {
                return WaitAdmission.Denied;
            }

            var expectedProject = ResolveTargetProject(context.Request.Path);
            return edgeReadToken.VerifyRead(context, token, expectedProject) is EdgeReadTokenClaims
                ? new WaitAdmission(true, null)
                : WaitAdmission.Denied;
        }

        if (!IsWellFormedToken(token))
        {
            return WaitAdmission.Denied;
        }

        if (await IsAuthorizedForAsync(context, context.Request.Path, cancellationToken))
        {
            return new WaitAdmission(true, null);
        }

        if (!coordinator.AdmitsUnreplicatedCaller(bookmark))
        {
            return WaitAdmission.Denied;
        }

        var slot = limiter.TryEnter(context.Connection.RemoteIpAddress);
        if (slot is null)
        {
            context.Response.Headers[BookmarkStatusHeader] = "throttled";
            return WaitAdmission.Denied;
        }

        if (PlatformReplication.IsStore(targetDatabase))
        {
            return new WaitAdmission(true, slot, UnknownCaller: true);
        }

        try
        {
            var systemCaughtUp = await coordinator.WaitForBookmarkAsync(SystemStore.SystemDb, bookmark, cancellationToken) switch
            {
                BookmarkReached => true,
                BookmarkTimedOut => false,
                StorageFailure => false,
            };
            if (systemCaughtUp)
            {
                auth.ForgetUnknownCaller(context);
                if (await IsAuthorizedForAsync(context, context.Request.Path, cancellationToken))
                {
                    slot.Refund();
                    return new WaitAdmission(true, slot);
                }
            }
            else
            {
                RequestAuth.InvalidateCallerCache(context);
            }
        }
        catch
        {
            slot.Dispose();
            throw;
        }

        slot.Dispose();
        return WaitAdmission.Denied;
    }

    public static bool IsWellFormedToken(string? token)
    {
        if (token is null)
        {
            return false;
        }

        var secret = token.StartsWith(SessionTokenPrefix, StringComparison.Ordinal)
            ? token.AsSpan(SessionTokenPrefix.Length)
            : token.StartsWith(ApiKeyTokenPrefix, StringComparison.Ordinal)
                ? token.AsSpan(ApiKeyTokenPrefix.Length)
                : [];
        return secret.Length == TokenSecretLength && secret.IndexOfAnyExcept(TokenSecretChars) < 0;
    }

    private async ValueTask<bool> IsAuthorizedForAsync(HttpContext context, PathString path, CancellationToken cancellationToken)
    {
        if (ResolveTargetProject(path) is { } projectId)
        {
            var access = await auth.AuthorizeProjectAsync(context, projectId, cancellationToken);
            return access switch
            {
                AuthorizedProjectAccess => true,
                AccessDenied => false,
            };
        }

        var caller = await auth.ResolveCallerAsync(context, cancellationToken);
        return caller switch
        {
            AuthenticatedUser => true,
            AuthenticatedApiKey => true,
            UnauthorizedCaller => false,
        };
    }

    public static string? ResolveTargetProject(PathString path)
    {
        var value = path.Value;
        if (value is null)
        {
            return null;
        }

        var remaining = value.AsSpan();
        var seg0 = NextSegment(ref remaining);
        if (!seg0.SequenceEqual("projects"))
        {
            return null;
        }

        var seg1 = NextSegment(ref remaining);
        var seg2 = NextSegment(ref remaining);
        var seg3 = NextSegment(ref remaining);
        var seg4 = NextSegment(ref remaining);
        if (IsKeySegment(seg1) && (seg2.SequenceEqual("buckets")
            || ParsedDatabaseRouteFeature.IsTenantBucket(seg2, seg3, seg4, StringComparison.Ordinal)))
        {
            return seg1.ToString();
        }

        return !seg4.IsEmpty
            && seg2.SequenceEqual("databases")
            && IsKeySegment(seg1)
            && IsKeySegment(seg3)
            ? seg1.ToString()
            : null;
    }

    public static bool CarriesCredentials(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var authHeaders = request.Headers.Authorization;
        for (var i = 0; i < authHeaders.Count; i++)
        {
            if (!string.IsNullOrEmpty(authHeaders[i]))
            {
                return true;
            }
        }

        return request.Headers.Cookie.Count > 0
            && request.Cookies.TryGetValue(RequestAuth.SessionCookieName, out var session)
            && !string.IsNullOrEmpty(session);
    }

    private static void ResolveRouteDatabase(
        HttpRequest request,
        ParsedDatabaseRouteFeature? route,
        out string? shortDatabase,
        out string? targetDatabase)
    {
        if (route is null)
        {
            shortDatabase = null;
            targetDatabase = SystemStore.SystemDb;
            return;
        }

        if (route.IsShortDatabase)
        {
            if (route.HasSegmentAfterDatabase)
            {
                shortDatabase = route.GetDatabaseName(request);
                targetDatabase = null;
                return;
            }

            shortDatabase = null;
            targetDatabase = SystemStore.SystemDb;
            return;
        }

        shortDatabase = null;
        if (route.IsBucketBookmarkRoute)
        {
            targetDatabase = FileCatalogStore.BookmarkDatabaseKey;
            return;
        }

        targetDatabase = route.IsCanonicalProjectsDatabase && route.HasSegmentAfterDatabase
            ? route.GetEngineKey(request)
            : SystemStore.SystemDb;
    }

    private static string ResolveEngineKey(ReadOnlySpan<char> projectId, ReadOnlySpan<char> databaseName) =>
        projectId.SequenceEqual(PlatformIdentity.ProjectId)
        && databaseName.SequenceEqual(PlatformIdentity.SystemDatabaseName)
            ? SystemStore.SystemDb
            : string.Concat("p_", projectId, "_", databaseName);

    public static string ResolveTargetDatabase(PathString path)
    {
        var value = path.Value;
        if (value is null)
        {
            return SystemStore.SystemDb;
        }

        var remaining = value.AsSpan();
        var seg0 = NextSegment(ref remaining);
        if (seg0.Equals("buckets", StringComparison.OrdinalIgnoreCase))
        {
            return FileCatalogStore.BookmarkDatabaseKey;
        }

        if (seg0.Equals("tenants", StringComparison.OrdinalIgnoreCase))
        {
            var tenantId = NextSegment(ref remaining);
            var section = NextSegment(ref remaining);
            return ParsedDatabaseRouteFeature.IsTenantBucket(seg0, tenantId, section, StringComparison.OrdinalIgnoreCase)
                ? FileCatalogStore.BookmarkDatabaseKey
                : SystemStore.SystemDb;
        }

        if (!seg0.SequenceEqual("projects"))
        {
            return SystemStore.SystemDb;
        }

        var seg1 = NextSegment(ref remaining);
        var seg2 = NextSegment(ref remaining);
        var seg3 = NextSegment(ref remaining);
        var seg4 = NextSegment(ref remaining);
        if (IsKeySegment(seg1) && (seg2.SequenceEqual("buckets")
            || ParsedDatabaseRouteFeature.IsTenantBucket(seg2, seg3, seg4, StringComparison.Ordinal)))
        {
            return FileCatalogStore.BookmarkDatabaseKey;
        }

        return !seg4.IsEmpty
            && seg2.SequenceEqual("databases")
            && IsKeySegment(seg1)
            && IsKeySegment(seg3)
            ? ResolveEngineKey(seg1, seg3)
            : SystemStore.SystemDb;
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
