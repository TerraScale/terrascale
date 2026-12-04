using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace TerraScale.Server.Infrastructure;

public readonly record struct RateLimitAllowed(int Remaining);

public readonly record struct RateLimitExceeded(TimeSpan RetryAfter);

public readonly union RateLimitDecision(RateLimitAllowed, RateLimitExceeded);

public sealed class LocalRateLimiter(SecurityConfig config, TimeProvider timeProvider)
{
    public const int MaxTrackedClients = 50_000;

    private const string UnknownClientKey = "unknown";
    private const int Ipv6PrefixBytes = 8;

    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(30);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, LinkedListNode<Bucket>> _buckets = new(StringComparer.Ordinal);
    private readonly LinkedList<Bucket> _recency = new();
    private DateTimeOffset _nextSweep = DateTimeOffset.MinValue;

    private sealed class Bucket(string key, DateTimeOffset windowStart)
    {
        public string Key { get; } = key;

        public DateTimeOffset WindowStart { get; set; } = windowStart;

        public int Count { get; set; }
    }

    public int Limit => config.AuthRateLimitPerMinute;

    public int TrackedClients
    {
        get
        {
            lock (_gate)
            {
                return _buckets.Count;
            }
        }
    }

    public RateLimitDecision Acquire(string clientKey)
    {
        var now = timeProvider.GetUtcNow();
        lock (_gate)
        {
            if (now >= _nextSweep)
            {
                SweepStale(now);
                _nextSweep = now + SweepInterval;
            }

            var bucket = ResolveBucket(clientKey, now);
            if (now - bucket.WindowStart >= Window)
            {
                bucket.WindowStart = now;
                bucket.Count = 0;
            }

            if (bucket.Count >= Limit)
            {
                var retryAfter = bucket.WindowStart + Window - now;
                return new RateLimitExceeded(retryAfter > TimeSpan.Zero ? retryAfter : TimeSpan.FromSeconds(1));
            }

            bucket.Count++;
            return new RateLimitAllowed(Limit - bucket.Count);
        }
    }

    public Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        if (!IsLimitedRoute(context.Request))
        {
            return next(context);
        }

        var decision = Acquire(ClientKey(context.Connection.RemoteIpAddress));
        return decision switch
        {
            RateLimitAllowed => next(context),
            RateLimitExceeded exceeded => RejectAsync(context, exceeded),
        };
    }

    public static string ClientKey(IPAddress? address)
    {
        if (address is null)
        {
            return UnknownClientKey;
        }

        var normalized = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        if (normalized.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return normalized.ToString();
        }

        Span<byte> bytes = stackalloc byte[16];
        normalized.TryWriteBytes(bytes, out _);
        bytes[Ipv6PrefixBytes..].Clear();
        return $"{new IPAddress(bytes)}/64";
    }

    private Bucket ResolveBucket(string clientKey, DateTimeOffset now)
    {
        if (_buckets.TryGetValue(clientKey, out var existing))
        {
            _recency.Remove(existing);
            _recency.AddLast(existing);
            return existing.Value;
        }

        while (_buckets.Count >= MaxTrackedClients && _recency.First is { } oldest)
        {
            _recency.RemoveFirst();
            _buckets.Remove(oldest.Value.Key);
        }

        var created = _recency.AddLast(new Bucket(clientKey, now));
        _buckets[clientKey] = created;
        return created.Value;
    }

    private void SweepStale(DateTimeOffset now)
    {
        var node = _recency.First;
        while (node is not null)
        {
            var next = node.Next;
            if (now - node.Value.WindowStart >= Window)
            {
                _recency.Remove(node);
                _buckets.Remove(node.Value.Key);
            }

            node = next;
        }
    }

    public static bool IsLimitedRoute(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var path = (request.Path.Value ?? string.Empty).TrimEnd('/');
        if (HttpMethods.IsPost(request.Method))
        {
            return PathIs(path, "/auth/login")
                || PathIs(path, "/auth/register")
                || PathIs(path, "/oauth/token")
                || PathIs(path, "/oauth/consent");
        }

        if (HttpMethods.IsGet(request.Method))
        {
            return PathIs(path, "/oauth/authorize")
                || PathIs(path, "/oauth/consent")
                || (path.StartsWith("/auth/social/", StringComparison.OrdinalIgnoreCase)
                    && (path.EndsWith("/start", StringComparison.OrdinalIgnoreCase)
                        || path.EndsWith("/callback", StringComparison.OrdinalIgnoreCase)));
        }

        return false;
    }

    private static bool PathIs(string path, string expected) =>
        string.Equals(path, expected, StringComparison.OrdinalIgnoreCase);

    private static async Task RejectAsync(HttpContext context, RateLimitExceeded exceeded)
    {
        var seconds = Math.Max(1L, (long)Math.Ceiling(exceeded.RetryAfter.TotalSeconds));
        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        context.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.WriteAsJsonAsync(
            new ApiError("rate_limited", $"Too many authentication requests. Retry after {seconds} seconds.", context.TraceIdentifier),
            ServerJson.Options,
            context.RequestAborted);
    }
}
