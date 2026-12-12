namespace TerraScale.Sdk;

internal enum SdkDuration
{
    Json,
    Long,
}

internal readonly record struct SdkCall(bool Idempotent, bool Replayable, SdkDuration Duration);

internal static class SdkOperations
{
    private const string IfNoneMatch = "If-None-Match";

    private const string IfMatch = "If-Match";

    private const string ExpectedUpdatedAt = "expectedUpdatedAt=";

    private static readonly string[] ReadOnlyPosts = ["query", "search", "aggregate", "live"];

    private static readonly string[] LongPosts = ["evict", "hydrate", "restore", "backups", "deploy", "rollback"];

    public static SdkCall Classify(
        HttpMethod method,
        string path,
        IReadOnlyList<KeyValuePair<string, string>> headers,
        HttpContent? content,
        bool stream)
    {
        var route = Route(path);
        var conditional = Conditional(path, headers);
        var idempotent = method.Method switch
        {
            "GET" or "HEAD" => true,
            "PUT" => !conditional,
            "DELETE" => !conditional && !route.StartsWith("auth/", StringComparison.Ordinal),
            "POST" => IsIdempotentPost(route),
            _ => false,
        };
        var replayable = content is null or PooledJsonContent or ByteArrayContent or ReadOnlyMemoryContent;
        var duration = stream || ((method == HttpMethod.Put || method == HttpMethod.Get) && IsObjectTransfer(route)) || (method == HttpMethod.Post && Contains(LongPosts, LastSegment(route)))
            ? SdkDuration.Long
            : SdkDuration.Json;
        return new SdkCall(idempotent, replayable, duration);
    }

    private static bool IsIdempotentPost(ReadOnlySpan<char> route) =>
        Contains(ReadOnlyPosts, LastSegment(route)) || IsIdempotentProjectPost(route);

    private static bool IsIdempotentProjectPost(ReadOnlySpan<char> route)
    {
        route = route.Trim('/');
        if (!NextSegment(ref route, out var s0) || !s0.SequenceEqual("projects"))
        {
            return false;
        }
        if (!NextSegment(ref route, out var s1) || s1.IsEmpty)
        {
            return false;
        }
        if (!NextSegment(ref route, out var s2))
        {
            return false;
        }
        if (s2.SequenceEqual("email"))
        {
            return route.IsEmpty;
        }
        if (!s2.SequenceEqual("queues"))
        {
            return false;
        }
        if (!NextSegment(ref route, out var s3) || s3.IsEmpty)
        {
            return false;
        }
        if (!NextSegment(ref route, out var s4) || !s4.SequenceEqual("jobs"))
        {
            return false;
        }
        if (route.IsEmpty)
        {
            return true;
        }
        if (!NextSegment(ref route, out var s5) || s5.IsEmpty)
        {
            return false;
        }
        if (!NextSegment(ref route, out var s6) || !route.IsEmpty)
        {
            return false;
        }
        return s6.SequenceEqual("complete") || s6.SequenceEqual("cancel");
    }

    private static bool NextSegment(ref ReadOnlySpan<char> remaining, out ReadOnlySpan<char> segment)
    {
        if (remaining.IsEmpty)
        {
            segment = default;
            return false;
        }
        var slash = remaining.IndexOf('/');
        if (slash < 0)
        {
            segment = remaining;
            remaining = default;
            return true;
        }
        segment = remaining[..slash];
        remaining = remaining[(slash + 1)..];
        return true;
    }

    private static ReadOnlySpan<char> Route(string path)
    {
        var span = path.AsSpan();
        var query = span.IndexOf('?');
        return query >= 0 ? span[..query] : span;
    }

    private static ReadOnlySpan<char> LastSegment(ReadOnlySpan<char> route)
    {
        var slash = route.LastIndexOf('/');
        return slash >= 0 ? route[(slash + 1)..] : route;
    }

    private static bool Contains(string[] values, ReadOnlySpan<char> segment)
    {
        foreach (var value in values)
        {
            if (segment.SequenceEqual(value))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsObjectTransfer(ReadOnlySpan<char> route)
    {
        var objects = route.IndexOf("/objects/", StringComparison.Ordinal);
        return objects > 0 && (route.StartsWith("buckets/", StringComparison.Ordinal) || route.Contains("/buckets/", StringComparison.Ordinal));
    }

    private static bool Conditional(string path, IReadOnlyList<KeyValuePair<string, string>> headers)
    {
        if (path.Contains(ExpectedUpdatedAt, StringComparison.Ordinal))
        {
            return true;
        }
        foreach (var (name, _) in headers)
        {
            if (string.Equals(name, IfNoneMatch, StringComparison.OrdinalIgnoreCase) || string.Equals(name, IfMatch, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}
