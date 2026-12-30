using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http.Features;

namespace TerraScale.Server.Features.Hosting.Edge.Proxy;

internal static class AppProxyHeaders
{
    public const string EventStreamMediaType = "text/event-stream";

    private static readonly HashSet<string> SafePassThroughHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "cache-control",
        "content-language",
        "etag",
        "last-modified",
        "retry-after",
        "vary",
    };

    public static bool IsEventStream(HttpResponseMessage upstream) =>
        string.Equals(upstream.Content.Headers.ContentType?.MediaType, EventStreamMediaType, StringComparison.OrdinalIgnoreCase);

    public static void ApplyPassThrough(HttpResponse target, HttpResponseMessage upstream, bool isEventStream)
    {
        target.StatusCode = (int)upstream.StatusCode;
        target.HttpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

        if (isEventStream)
        {
            ApplyEventStreamHeaders(target, upstream.Content.Headers.ContentType?.CharSet);
            return;
        }

        if (upstream.Content.Headers.ContentType is { } contentType && IsSafeValue(contentType.ToString()))
        {
            target.ContentType = contentType.ToString();
        }

        CopySafe(target.Headers, upstream.Headers);
        CopySafe(target.Headers, upstream.Content.Headers);
    }

    public static void ApplyEventStreamHeaders(HttpResponse target, string? charset = null)
    {
        target.HttpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        target.ContentType = IsSafeCharset(charset)
            ? $"{EventStreamMediaType}; charset={charset}"
            : EventStreamMediaType;
        target.Headers.CacheControl = "no-cache, no-store, no-transform";
        target.Headers["X-Accel-Buffering"] = "no";
    }

    private static void CopySafe(IHeaderDictionary target, HttpHeaders source)
    {
        foreach (var (name, values) in source)
        {
            if (!SafePassThroughHeaders.Contains(name))
            {
                continue;
            }

            List<string>? clean = null;
            foreach (var value in values)
            {
                if (IsSafeValue(value))
                {
                    clean ??= [];
                    clean.Add(value);
                }
            }

            if (clean is { Count: > 0 })
            {
                target[name] = clean.ToArray();
            }
        }
    }

    private static bool IsSafeCharset(string? charset)
    {
        if (string.IsNullOrEmpty(charset) || charset.Length > 32)
        {
            return false;
        }

        for (var i = 0; i < charset.Length; i++)
        {
            var c = charset[i];
            if (c is not ((>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-' or '_'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsSafeValue(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c == '\t')
            {
                continue;
            }

            if (c < 0x20 || c == 0x7F)
            {
                return false;
            }
        }

        return true;
    }
}

internal struct SseBoundaryTracker
{
    private byte state;

    public readonly bool IsAtBoundary => state == 0;

    public readonly bool IsMidLine => state is 1 or 2;

    public void Advance(ReadOnlySpan<byte> chunk)
    {
        var current = state;
        for (var i = 0; i < chunk.Length; i++)
        {
            var b = chunk[i];
            current = b switch
            {
                (byte)'\n' => current switch
                {
                    0 => 0,
                    2 => 3,
                    3 => 0,
                    _ => 3,
                },
                (byte)'\r' => current switch
                {
                    0 => 0,
                    2 => 0,
                    3 => 0,
                    _ => 2,
                },
                _ => 1,
            };
        }

        state = current;
    }
}
