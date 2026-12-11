using System.Buffers;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public sealed class ReplicationBookmarkMiddleware(
    RequestDelegate next,
    ReplicationCoordinator coordinator,
    RequestAuth auth,
    UnreplicatedWaitLimiter limiter)
{
    public const string BookmarkHeader = "X-TerraScale-Bookmark";
    public const string BookmarkStatusHeader = "X-TerraScale-Bookmark-Status";
    public const string CatchingUpCode = "replication_catching_up";
    public const string UnavailableCode = "replication_unavailable";
    public const string ReplicationStatusHeader = "X-TerraScale-Replication-Status";

    private static readonly PathString InternalPrefix = new("/internal/replication");

    private const string SessionTokenPrefix = "ts_sess_";
    private const string ApiKeyTokenPrefix = "ts_key_";
    private const int TokenSecretLength = 64;

    private static readonly SearchValues<char> TokenSecretChars = SearchValues.Create("0123456789abcdef");

    private static readonly SearchValues<char> KeySegmentChars =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_-");

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Request.Path.StartsWithSegments(InternalPrefix))
        {
            await next(context);
            return;
        }

        var shortDatabase = ResolveShortRouteDatabase(context.Request.Path);
        var targetDatabase = shortDatabase is null
            ? ResolveTargetDatabase(context.Request.Path)
            : await ResolveShortTargetAsync(context, shortDatabase, context.RequestAborted);
        if (context.Request.Headers.TryGetValue(BookmarkHeader, out var bookmarkHeader)
            && bookmarkHeader.Count > 0
            && bookmarkHeader.ToString() is { Length: > 0 } raw
            && CausalBookmark.TryParse(raw, out var bookmark)
            && CarriesCredentials(context.Request))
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

        if (targetDatabase is { } gated && await RefusedByReadGateAsync(context, gated, shortDatabase, context.RequestAborted))
        {
            return;
        }

        if (IsReadOnlyMethod(context.Request.Method))
        {
            await next(context);
            return;
        }

        var slot = coordinator.BeginCommitScope();
        var resolvedTarget = targetDatabase;
        context.Response.OnStarting(() =>
        {
            var responseTarget = resolvedTarget ?? StampedShortTarget(context, shortDatabase) ?? SystemStore.SystemDb;
            if (slot.ResolveForResponse(responseTarget, context.Response.StatusCode) is { } written)
            {
                context.Response.Headers[BookmarkHeader] = written.Format();
            }

            return Task.CompletedTask;
        });

        await next(context);
    }

    private async ValueTask<bool> MayTriggerFirstAccessAsync(HttpContext context, string? shortDatabase, CancellationToken cancellationToken) =>
        shortDatabase is not null
        || (CarriesCredentials(context.Request) && await IsAuthorizedForAsync(context, context.Request.Path, cancellationToken));

    private ValueTask<bool> RefusedByReadGateAsync(HttpContext context, string databaseKey, string? shortDatabase, CancellationToken cancellationToken) =>
        coordinator.CheckReadGate(databaseKey) switch
        {
            GateOpen => ValueTask.FromResult(false),
            GateCatchingUp => CatchUpIfAuthorizedAsync(context, databaseKey, shortDatabase, cancellationToken),
            GateStale => ValueTask.FromResult(MarkBehind(context)),
            GateUnavailable => RefuseIfAuthorizedAsync(context, new GateUnavailable(databaseKey), shortDatabase, cancellationToken),
        };

    private async ValueTask<bool> CatchUpIfAuthorizedAsync(HttpContext context, string databaseKey, string? shortDatabase, CancellationToken cancellationToken) =>
        await MayTriggerFirstAccessAsync(context, shortDatabase, cancellationToken)
        && await ApplyGateAsync(context, await coordinator.PassReadGateAsync(databaseKey, cancellationToken));

    private async ValueTask<bool> RefuseIfAuthorizedAsync(HttpContext context, ReadGateOutcome gate, string? shortDatabase, CancellationToken cancellationToken) =>
        await MayTriggerFirstAccessAsync(context, shortDatabase, cancellationToken) && await ApplyGateAsync(context, gate);

    private static ValueTask<bool> ApplyGateAsync(HttpContext context, ReadGateOutcome gate) =>
        gate switch
        {
            GateOpen => ValueTask.FromResult(false),
            GateStale => ValueTask.FromResult(MarkBehind(context)),
            GateCatchingUp => RefuseAsync(context, CatchingUpCode, "This node is still catching up on this database from its peers; retry shortly."),
            GateUnavailable => RefuseAsync(context, UnavailableCode, "This node holds no copy of this database yet and has not heard from every peer whether one exists; retry shortly."),
        };

    private static bool MarkBehind(HttpContext context)
    {
        context.Response.Headers[ReplicationStatusHeader] = "behind";
        return false;
    }

    private static async ValueTask<bool> RefuseAsync(HttpContext context, string code, string message)
    {
        context.Response.Headers.RetryAfter = "1";
        await RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, code, message).ExecuteAsync(context);
        return true;
    }

    private static bool IsReadOnlyMethod(string method) =>
        HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method);

    private async ValueTask WaitAdmittedAsync(HttpContext context, string targetDatabase, CausalBookmark bookmark, CancellationToken cancellationToken)
    {
        var admission = await AdmitWaitAsync(context, targetDatabase, bookmark, cancellationToken);
        using (admission.Slot)
        {
            if (admission.Admitted)
            {
                await WaitAndReportAsync(context, targetDatabase, bookmark, admission.InvalidateCallerCache, cancellationToken);
            }
        }
    }

    private async ValueTask WaitAndReportAsync(
        HttpContext context,
        string targetDatabase,
        CausalBookmark bookmark,
        bool invalidateCallerCache,
        CancellationToken cancellationToken)
    {
        var waited = await coordinator.WaitForBookmarkAsync(targetDatabase, bookmark, cancellationToken);
        if (invalidateCallerCache)
        {
            RequestAuth.InvalidateCallerCache(context);
        }

        context.Response.Headers[BookmarkStatusHeader] = waited switch
        {
            BookmarkReached => "reached",
            BookmarkTimedOut => "timeout",
            StorageFailure => "error",
        };
    }

    private async ValueTask<string?> ResolveShortTargetAsync(HttpContext context, string database, CancellationToken cancellationToken)
    {
        if (!CarriesCredentials(context.Request))
        {
            return null;
        }

        var caller = await auth.ResolveCallerAsync(context, cancellationToken);
        return caller switch
        {
            AuthenticatedApiKey key => SystemStore.ResolveEngineKey(key.ProjectId, database),
            AuthenticatedUser => null,
            UnauthorizedCaller => null,
        };
    }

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

        RequestAuth.InvalidateCallerCache(context);
        if (await ResolveShortTargetAsync(context, database, cancellationToken) is not { } target)
        {
            return null;
        }

        if (coordinator.ShouldWaitForBookmark(target, bookmark))
        {
            await WaitAndReportAsync(context, target, bookmark, invalidateCallerCache: false, cancellationToken);
        }

        return target;
    }

    private static string? StampedShortTarget(HttpContext context, string? shortDatabase) =>
        shortDatabase is not null
        && context.Items.TryGetValue(RequestAuth.AnalyticsProjectItem, out var project)
        && project is string projectId
        && context.Items.TryGetValue(RequestAuth.AnalyticsDatabaseItem, out var stamped)
        && stamped is string database
        && string.Equals(database, shortDatabase, StringComparison.Ordinal)
            ? SystemStore.ResolveEngineKey(projectId, database)
            : null;

    private readonly record struct WaitAdmission(bool Admitted, IDisposable? Slot, bool InvalidateCallerCache = false)
    {
        public static WaitAdmission Denied => new(false, null, false);
    }

    private async ValueTask<WaitAdmission> AdmitWaitAsync(
        HttpContext context,
        string targetDatabase,
        CausalBookmark bookmark,
        CancellationToken cancellationToken)
    {
        if (!IsWellFormedToken(RequestAuth.ExtractToken(context)))
        {
            return WaitAdmission.Denied;
        }

        if (await IsAuthorizedForAsync(context, context.Request.Path, cancellationToken))
        {
            return new WaitAdmission(true, null, InvalidateCallerCache: false);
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

        if (string.Equals(targetDatabase, SystemStore.SystemDb, StringComparison.Ordinal))
        {
            return new WaitAdmission(true, slot, InvalidateCallerCache: true);
        }

        try
        {
            var systemCaughtUp = await coordinator.WaitForBookmarkAsync(SystemStore.SystemDb, bookmark, cancellationToken) switch
            {
                BookmarkReached => true,
                BookmarkTimedOut => false,
                StorageFailure => false,
            };
            RequestAuth.InvalidateCallerCache(context);
            if (systemCaughtUp && await IsAuthorizedForAsync(context, context.Request.Path, cancellationToken))
            {
                return new WaitAdmission(true, slot, InvalidateCallerCache: false);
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
        if (seg2.SequenceEqual("buckets") && IsKeySegment(seg1))
        {
            return seg1.ToString();
        }

        var seg3 = NextSegment(ref remaining);
        var seg4 = NextSegment(ref remaining);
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

        return request.Cookies.TryGetValue(RequestAuth.SessionCookieName, out var session) && !string.IsNullOrEmpty(session);
    }

    public static string? ResolveShortRouteDatabase(PathString path)
    {
        var value = path.Value;
        if (value is null)
        {
            return null;
        }

        var remaining = value.AsSpan();
        var seg0 = NextSegment(ref remaining);
        if (!seg0.Equals("databases", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var seg1 = NextSegment(ref remaining);
        var seg2 = NextSegment(ref remaining);
        return !seg2.IsEmpty && IsKeySegment(seg1) ? seg1.ToString() : null;
    }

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

        if (!seg0.SequenceEqual("projects"))
        {
            return SystemStore.SystemDb;
        }

        var seg1 = NextSegment(ref remaining);
        var seg2 = NextSegment(ref remaining);
        if (seg2.SequenceEqual("buckets") && IsKeySegment(seg1))
        {
            return FileCatalogStore.BookmarkDatabaseKey;
        }

        var seg3 = NextSegment(ref remaining);
        var seg4 = NextSegment(ref remaining);
        return !seg4.IsEmpty
            && seg2.SequenceEqual("databases")
            && IsKeySegment(seg1)
            && IsKeySegment(seg3)
            ? SystemStore.ResolveEngineKey(seg1.ToString(), seg3.ToString())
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
