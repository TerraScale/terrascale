using System.Buffers;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public sealed class ReplicationBookmarkMiddleware(RequestDelegate next, ReplicationCoordinator coordinator)
{
    public const string BookmarkHeader = "X-TerraScale-Bookmark";
    public const string BookmarkStatusHeader = "X-TerraScale-Bookmark-Status";

    private static readonly PathString InternalPrefix = new("/internal/replication");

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
            var waited = await coordinator.WaitForBookmarkAsync(targetDatabase, bookmark, context.RequestAborted);
            context.Response.Headers[BookmarkStatusHeader] = waited switch
            {
                BookmarkReached => "reached",
                BookmarkTimedOut => "timeout",
                StorageFailure => "error",
            };
        }

        var slot = coordinator.BeginCommitScope();
        context.Response.OnStarting(() =>
        {
            if (slot.Resolve(targetDatabase) is { } written)
            {
                context.Response.Headers[BookmarkHeader] = written.Format();
            }

            return Task.CompletedTask;
        });

        await next(context);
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
