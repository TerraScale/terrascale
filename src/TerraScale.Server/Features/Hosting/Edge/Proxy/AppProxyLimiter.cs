using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Edge.Proxy;

internal sealed class AppProxyLimiter(int maxPerApp, int maxPerUser)
{
    private readonly Lock gate = new();
    private readonly Dictionary<AppKey, int> perApp = [];
    private readonly Dictionary<UserKey, int> perUser = [];

    public int MaxPerApp { get; } = maxPerApp > 0 ? maxPerApp : throw new ArgumentOutOfRangeException(nameof(maxPerApp));
    public int MaxPerUser { get; } = maxPerUser > 0 ? maxPerUser : throw new ArgumentOutOfRangeException(nameof(maxPerUser));

    public Lease? TryAcquire(AppKey app, string? userId)
    {
        ArgumentNullException.ThrowIfNull(app);
        lock (gate)
        {
            var appCount = perApp.GetValueOrDefault(app);
            if (appCount >= MaxPerApp)
            {
                return null;
            }

            UserKey? userKey = null;
            var userCount = 0;
            if (!string.IsNullOrEmpty(userId))
            {
                var key = new UserKey(app, userId);
                userCount = perUser.GetValueOrDefault(key);
                if (userCount >= MaxPerUser)
                {
                    return null;
                }

                userKey = key;
            }

            perApp[app] = appCount + 1;
            if (userKey is { } uk)
            {
                perUser[uk] = userCount + 1;
            }

            return new Lease(this, app, userKey);
        }
    }

    public int ActiveForApp(AppKey app)
    {
        lock (gate)
        {
            return perApp.GetValueOrDefault(app);
        }
    }

    public int ActiveForUser(AppKey app, string userId)
    {
        lock (gate)
        {
            return perUser.GetValueOrDefault(new UserKey(app, userId));
        }
    }

    private void Release(AppKey app, UserKey? userKey)
    {
        lock (gate)
        {
            if (perApp.TryGetValue(app, out var appCount))
            {
                if (appCount <= 1)
                {
                    perApp.Remove(app);
                }
                else
                {
                    perApp[app] = appCount - 1;
                }
            }

            if (userKey is { } uk && perUser.TryGetValue(uk, out var userCount))
            {
                if (userCount <= 1)
                {
                    perUser.Remove(uk);
                }
                else
                {
                    perUser[uk] = userCount - 1;
                }
            }
        }
    }

    internal readonly record struct UserKey(AppKey App, string UserId);

    internal sealed class Lease(AppProxyLimiter owner, AppKey app, UserKey? userKey) : IDisposable
    {
        private int released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
            {
                owner.Release(app, userKey);
            }
        }
    }
}
