using System.Globalization;

namespace TerraScale.Server.Infrastructure;

public readonly record struct RateLimitAllowed(int Remaining);

public readonly record struct RateLimitExceeded(TimeSpan RetryAfter);

public readonly union RateLimitDecision(RateLimitAllowed, RateLimitExceeded);

public sealed class LocalRateLimiter(SecurityConfig config, TimeProvider timeProvider)
{
    public const int MaxTrackedClients = 50_000;

    private const string OverflowKey = "\u0000overflow";
    private const string UnknownClientKey = "unknown";

    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(30);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Bucket> _buckets = new(StringComparer.Ordinal);
    private DateTimeOffset _nextSweep = DateTimeOffset.MinValue;

    private sealed class Bucket(DateTimeOffset windowStart)
    {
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

            var key = _buckets.ContainsKey(clientKey) || _buckets.Count < MaxTrackedClients ? clientKey : OverflowKey;
            if (!_buckets.TryGetValue(key, out var bucket))
            {
                bucket = new Bucket(now);
                _buckets[key] = bucket;
            }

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

        var clientKey = context.Connection.RemoteIpAddress?.ToString() ?? UnknownClientKey;
        var decision = Acquire(clientKey);
        return decision switch
        {
            RateLimitAllowed => next(context),
            RateLimitExceeded exceeded => RejectAsync(context, exceeded),
        };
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
                || (path.StartsWith("/auth/social/", StringComparison.OrdinalIgnoreCase)
                    && path.EndsWith("/start", StringComparison.OrdinalIgnoreCase));
        }

        return false;
    }

    private void SweepStale(DateTimeOffset now)
    {
        List<string>? stale = null;
        foreach (var (key, bucket) in _buckets)
        {
            if (now - bucket.WindowStart >= Window)
            {
                (stale ??= []).Add(key);
            }
        }

        if (stale is null)
        {
            return;
        }

        foreach (var key in stale)
        {
            _buckets.Remove(key);
        }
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
