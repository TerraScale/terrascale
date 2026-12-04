using System.Buffers;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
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

        var targetDatabase = ResolveTargetDatabase(context.Request.Path);
        if (context.Request.Headers[BookmarkHeader].ToString() is { Length: > 0 } raw
            && CausalBookmark.TryParse(raw, out var bookmark)
            && CarriesCredentials(context.Request)
            && coordinator.ShouldWaitForBookmark(targetDatabase, bookmark))
        {
            var admission = await AdmitWaitAsync(context, targetDatabase, bookmark, context.RequestAborted);
            using (admission.Slot)
            {
                if (admission.Admitted)
                {
                    var waited = await coordinator.WaitForBookmarkAsync(targetDatabase, bookmark, context.RequestAborted);
                    context.Response.Headers[BookmarkStatusHeader] = waited switch
                    {
                        BookmarkReached => "reached",
                        BookmarkTimedOut => "timeout",
                        StorageFailure => "error",
                    };
                }
            }
        }

        var slot = coordinator.BeginCommitScope();
        context.Response.OnStarting(() =>
        {
            if (slot.ResolveForResponse(targetDatabase, context.Response.StatusCode) is { } written)
            {
                context.Response.Headers[BookmarkHeader] = written.Format();
            }

            return Task.CompletedTask;
        });

        await next(context);
    }

    private readonly record struct WaitAdmission(bool Admitted, IDisposable? Slot)
    {
        public static WaitAdmission Denied => new(false, null);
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

        if (string.Equals(targetDatabase, SystemStore.SystemDb, StringComparison.Ordinal))
        {
            return new WaitAdmission(true, slot);
        }

        try
        {
            var systemCaughtUp = await coordinator.WaitForBookmarkAsync(SystemStore.SystemDb, bookmark, cancellationToken) switch
            {
                BookmarkReached => true,
                BookmarkTimedOut => false,
                StorageFailure => false,
            };
            if (systemCaughtUp && await IsAuthorizedForAsync(context, context.Request.Path, cancellationToken))
            {
                return new WaitAdmission(true, slot);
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

        var segments = value.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length > 4
            && segments[0] == "projects"
            && segments[2] == "databases"
            && IsKeySegment(segments[1])
            && IsKeySegment(segments[3])
            ? segments[1]
            : null;
    }

    public static bool CarriesCredentials(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Headers.Authorization.ToString().Length > 0
            || request.Cookies.TryGetValue(RequestAuth.SessionCookieName, out var session) && !string.IsNullOrEmpty(session);
    }

    public static string ResolveTargetDatabase(PathString path)
    {
        var value = path.Value;
        if (value is null)
        {
            return SystemStore.SystemDb;
        }

        var segments = value.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length > 4
            && segments[0] == "projects"
            && segments[2] == "databases"
            && IsKeySegment(segments[1])
            && IsKeySegment(segments[3])
            ? SystemStore.ProjectDbKey(segments[1], segments[3])
            : SystemStore.SystemDb;
    }

    private static bool IsKeySegment(string segment) =>
        segment.Length is > 0 and <= 128
        && segment.AsSpan().IndexOfAnyExcept(KeySegmentChars) < 0;
}
