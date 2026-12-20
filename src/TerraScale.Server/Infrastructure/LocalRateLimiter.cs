using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace TerraScale.Server.Infrastructure;

public readonly record struct RateLimitAllowed(int Remaining);

public readonly record struct RateLimitExceeded(TimeSpan RetryAfter);

public readonly union RateLimitDecision(RateLimitAllowed, RateLimitExceeded);

public readonly record struct NotRateLimited;

public readonly record struct AuthRateLimit;

public readonly record struct BillingRateLimit;

public readonly record struct StripeWebhookRateLimit;

public readonly union RateLimitPolicy(NotRateLimited, AuthRateLimit, BillingRateLimit, StripeWebhookRateLimit);

public sealed class LocalRateLimiterMiddleware(RequestDelegate next, LocalRateLimiter limiter)
{
    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var rawPath = context.Request.Path.Value;
        if (string.IsNullOrEmpty(rawPath) || rawPath.Length < 6 || rawPath[0] != '/')
        {
            return next(context);
        }

        var first = rawPath[1];
        if (first is not ('a' or 'A' or 'o' or 'O' or 'b' or 'B')
            && !(first is 'p' or 'P' && rawPath.StartsWith("/projects/invites/", StringComparison.OrdinalIgnoreCase)))
        {
            return next(context);
        }

        return limiter.InvokeAsync(context, next);
    }
}

public sealed class LocalRateLimiter(SecurityConfig config, TimeProvider timeProvider)
{
    public const int MaxTrackedClients = 50_000;
    public const string LoginEmailKeyPrefix = "login-email:";

    private const string UnknownClientKey = "unknown";
    private const int Ipv6PrefixBytes = 8;
    private const int EvictionScanLimit = 256;

    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MinimumRetryAfter = TimeSpan.FromSeconds(1);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, LinkedListNode<Bucket>> _buckets = new(StringComparer.Ordinal);
    private readonly LinkedList<Bucket> _recency = new();
    private DateTimeOffset _nextSweep = DateTimeOffset.MinValue;

    private sealed class Bucket(string key, int limit, DateTimeOffset windowStart)
    {
        public string Key { get; } = key;

        public int Limit { get; set; } = limit;

        public DateTimeOffset WindowStart { get; set; } = windowStart;

        public int Previous { get; set; }

        public int Current { get; set; }
    }

    public int Limit => config.AuthRateLimitPerMinute;

    public int LoginEmailLimit => config.LoginEmailRateLimitPerMinute;

    public int StripeWebhookLimit => config.StripeWebhookRateLimitPerMinute;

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

    public RateLimitDecision Acquire(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var limit = key.StartsWith(LoginEmailKeyPrefix, StringComparison.Ordinal) ? LoginEmailLimit : Limit;
        return Acquire(key, limit);
    }

    public RateLimitDecision Acquire(string key, int limit)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        var now = timeProvider.GetUtcNow();
        lock (_gate)
        {
            if (now >= _nextSweep)
            {
                SweepStale(now);
                _nextSweep = now + SweepInterval;
            }

            if (ResolveBucket(key, limit, now) is not { } bucket)
            {
                return new RateLimitExceeded(MinimumRetryAfter);
            }

            bucket.Limit = limit;
            Roll(bucket, now);
            var estimate = Estimate(bucket, now);
            if (estimate + 1 > limit)
            {
                return new RateLimitExceeded(RetryAfter(bucket, now, limit));
            }

            bucket.Current++;
            return new RateLimitAllowed(Math.Max(0, (int)Math.Floor(limit - Estimate(bucket, now))));
        }
    }

    public Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        var policy = PolicyFor(context.Request);
        if (policy is NotRateLimited)
        {
            return next(context);
        }

        var client = ClientKey(context.Connection.RemoteIpAddress);
        RateLimitDecision decision = policy switch
        {
            NotRateLimited => new RateLimitAllowed(int.MaxValue),
            AuthRateLimit => Acquire(client, Limit),
            BillingRateLimit => Acquire("billing:" + client, Limit),
            StripeWebhookRateLimit => Acquire("stripe-webhook:" + client, StripeWebhookLimit),
        };
        return decision switch
        {
            RateLimitAllowed => next(context),
            RateLimitExceeded exceeded => RejectAsync(context, exceeded, policy),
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

    public static bool IsLimitedRoute(HttpRequest request) => PolicyFor(request) switch
    {
        NotRateLimited => false,
        AuthRateLimit => true,
        BillingRateLimit => true,
        StripeWebhookRateLimit => true,
    };

    public static RateLimitPolicy PolicyFor(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var rawPath = request.Path.Value;
        if (string.IsNullOrEmpty(rawPath) || rawPath.Length < 6 || rawPath[0] != '/')
        {
            return new NotRateLimited();
        }

        var first = rawPath[1];
        if (first is not ('a' or 'A' or 'o' or 'O' or 'b' or 'B' or 'p' or 'P'))
        {
            return new NotRateLimited();
        }

        var path = rawPath.AsSpan().TrimEnd('/');
        if (HttpMethods.IsPost(request.Method))
        {
            if (PathIs(path, "/auth/login")
                || PathIs(path, "/auth/login/code")
                || PathIs(path, "/auth/login/code/verify")
                || PathIs(path, "/auth/login/magic")
                || PathIs(path, "/auth/login/magic/verify")
                || PathIs(path, "/auth/register")
                || PathIs(path, "/auth/password")
                || PathIs(path, "/auth/verify-email")
                || PathIs(path, "/auth/resend-verification")
                || PathIs(path, "/auth/forgot-password")
                || PathIs(path, "/auth/reset-password")
                || PathIs(path, "/auth/email-change")
                || path.StartsWith("/auth/email-change/", StringComparison.OrdinalIgnoreCase)
                || PathIs(path, "/auth/me/export")
                || path.StartsWith("/auth/passkeys/", StringComparison.OrdinalIgnoreCase)
                || PathIs(path, "/oauth/token")
                || PathIs(path, "/oauth/revoke")
                || PathIs(path, "/oauth/authorize")
                || path.StartsWith("/auth/mfa/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("/projects/invites/", StringComparison.OrdinalIgnoreCase))
            {
                return new AuthRateLimit();
            }

            if (PathIs(path, "/billing/checkout") || PathIs(path, "/billing/portal"))
            {
                return new BillingRateLimit();
            }

            if (PathIs(path, "/billing/webhook") || path.StartsWith("/billing/webhook/", StringComparison.OrdinalIgnoreCase))
            {
                return new StripeWebhookRateLimit();
            }

            return new NotRateLimited();
        }

        if ((HttpMethods.IsPatch(request.Method) || HttpMethods.IsDelete(request.Method))
            && path.StartsWith("/auth/passkeys/", StringComparison.OrdinalIgnoreCase))
        {
            return new AuthRateLimit();
        }

        if (HttpMethods.IsGet(request.Method)
            && (PathIs(path, "/oauth/authorize")
                || PathIs(path, "/auth/me/export")
                || PathIs(path, "/oauth/consent")
                || (path.StartsWith("/auth/social/", StringComparison.OrdinalIgnoreCase)
                    && (path.EndsWith("/start", StringComparison.OrdinalIgnoreCase)
                        || path.EndsWith("/callback", StringComparison.OrdinalIgnoreCase)))))
        {
            return new AuthRateLimit();
        }

        return new NotRateLimited();
    }

    private static void Roll(Bucket bucket, DateTimeOffset now)
    {
        var elapsed = now - bucket.WindowStart;
        if (elapsed < Window)
        {
            return;
        }

        if (elapsed < Window + Window)
        {
            bucket.Previous = bucket.Current;
            bucket.WindowStart += Window;
        }
        else
        {
            bucket.Previous = 0;
            bucket.WindowStart = now;
        }

        bucket.Current = 0;
    }

    private static double Estimate(Bucket bucket, DateTimeOffset now)
    {
        var fraction = Math.Clamp((now - bucket.WindowStart) / Window, 0d, 1d);
        return (bucket.Previous * (1d - fraction)) + bucket.Current;
    }

    private static bool IsLimited(Bucket bucket, DateTimeOffset now)
    {
        var elapsed = now - bucket.WindowStart;
        if (elapsed >= Window + Window)
        {
            return false;
        }

        if (elapsed >= Window)
        {
            var fraction = Math.Clamp((elapsed - Window) / Window, 0d, 1d);
            return bucket.Current * (1d - fraction) + 1 > bucket.Limit;
        }

        return Estimate(bucket, now) + 1 > bucket.Limit;
    }

    private static TimeSpan RetryAfter(Bucket bucket, DateTimeOffset now, int limit)
    {
        var windowEnd = bucket.WindowStart + Window;
        TimeSpan wait;
        if (bucket.Current + 1 > limit)
        {
            var neededFraction = Math.Clamp(1d - ((limit - 1d) / bucket.Current), 0d, 1d);
            wait = windowEnd - now + (Window * neededFraction);
        }
        else
        {
            var neededFraction = bucket.Previous == 0
                ? 0d
                : Math.Clamp(1d - ((limit - 1d - bucket.Current) / bucket.Previous), 0d, 1d);
            wait = bucket.WindowStart + (Window * neededFraction) - now;
        }

        return wait < MinimumRetryAfter ? MinimumRetryAfter : wait > Window ? Window : wait;
    }

    private Bucket? ResolveBucket(string key, int limit, DateTimeOffset now)
    {
        if (_buckets.TryGetValue(key, out var existing))
        {
            _recency.Remove(existing);
            _recency.AddLast(existing);
            return existing.Value;
        }

        while (_buckets.Count >= MaxTrackedClients)
        {
            if (!EvictOne(now))
            {
                return null;
            }
        }

        var created = _recency.AddLast(new Bucket(key, limit, now));
        _buckets[key] = created;
        return created.Value;
    }

    private bool EvictOne(DateTimeOffset now)
    {
        var node = _recency.First;
        var scanned = 0;
        while (node is not null && scanned < EvictionScanLimit)
        {
            if (!IsLimited(node.Value, now))
            {
                _recency.Remove(node);
                _buckets.Remove(node.Value.Key);
                return true;
            }

            node = node.Next;
            scanned++;
        }

        return false;
    }

    private void SweepStale(DateTimeOffset now)
    {
        var node = _recency.First;
        while (node is not null)
        {
            var next = node.Next;
            if (now - node.Value.WindowStart >= Window + Window)
            {
                _recency.Remove(node);
                _buckets.Remove(node.Value.Key);
            }

            node = next;
        }
    }

    private static bool PathIs(ReadOnlySpan<char> path, string expected) =>
        path.Equals(expected, StringComparison.OrdinalIgnoreCase);

    private static async Task RejectAsync(HttpContext context, RateLimitExceeded exceeded, RateLimitPolicy policy)
    {
        var seconds = Math.Max(1L, (long)Math.Ceiling(exceeded.RetryAfter.TotalSeconds));
        var subject = policy switch
        {
            NotRateLimited => "rate-limited",
            AuthRateLimit => "authentication",
            BillingRateLimit => "billing",
            StripeWebhookRateLimit => "billing webhook",
        };
        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        context.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.WriteAsJsonAsync(
            new ApiError("rate_limited", $"Too many {subject} requests. Retry after {seconds} seconds.", context.TraceIdentifier),
            ServerJson.Options,
            context.RequestAborted);
    }
}
