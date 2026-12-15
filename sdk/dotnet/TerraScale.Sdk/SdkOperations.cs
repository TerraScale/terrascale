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

    private static readonly string[] ReadOnlyPosts = ["query", "search", "vector-search", "aggregate", "live"];

    private static readonly string[] LongPosts = ["evict", "hydrate", "restore", "backups"];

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
            "POST" => Contains(ReadOnlyPosts, LastSegment(route)) || IsTenantEnsure(route),
            _ => false,
        };
        var replayable = content is null or PooledJsonContent or ByteArrayContent or ReadOnlyMemoryContent;
        var duration = stream || ((method == HttpMethod.Put || method == HttpMethod.Get) && IsObjectTransfer(route)) || (method == HttpMethod.Post && Contains(LongPosts, LastSegment(route)))
            ? SdkDuration.Long
            : SdkDuration.Json;
        return new SdkCall(idempotent, replayable, duration);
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

    private static bool IsTenantEnsure(ReadOnlySpan<char> route)
    {
        const string projects = "projects/";
        const string tenants = "tenants/";
        if (!route.StartsWith(projects, StringComparison.Ordinal))
        {
            return false;
        }
        var scoped = route[projects.Length..];
        var project = scoped.IndexOf('/');
        if (project <= 0)
        {
            return false;
        }
        scoped = scoped[(project + 1)..];
        if (scoped.SequenceEqual("tenants"))
        {
            return true;
        }
        if (!scoped.StartsWith(tenants, StringComparison.Ordinal))
        {
            return false;
        }
        var tenant = scoped[tenants.Length..];
        var next = tenant.IndexOf('/');
        return next > 0 && tenant[(next + 1)..].SequenceEqual("databases");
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
