using System.Globalization;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting;

internal sealed class AppHostInitializer(HostingSchema schema) : IServerInitializer
{
    public async ValueTask<StartupOutcome> InitializeServerAsync(CancellationToken cancellationToken) =>
        await schema.InitializeAsync(cancellationToken) switch
        {
            HostingSuccess => new StartupReady(),
            HostingError error => new StartupFailed("Application hosting", error.Message),
        };
}

internal static class AppHostRegistration
{
    private const int RequestsPerClientAndApp = 600;
    private const int RequestsPerClient = 3000;

    internal static IServiceCollection AddHostedApps(this IServiceCollection services, ServerConfig config)
    {
        var domain = Environment.GetEnvironmentVariable("TS_APPS_DOMAIN")?.Trim().TrimEnd('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(domain))
        {
            return services;
        }

        var origins = new AppOrigins(domain, config.Port);
        var publicHost = new Uri(config.PublicUrl).Host;
        var local = domain == "localhost" && config.IsLocalDev;
        if (!AppOrigins.IsValidDomain(domain) || domain.Length > 193
            || (!local && (domain == "localhost" || origins.Owns(publicHost)
                || domain.EndsWith("." + publicHost, StringComparison.OrdinalIgnoreCase))))
        {
            throw new InvalidOperationException("Use a separate domain for TS_APPS_DOMAIN or localhost with TS_LOCAL_DEV.");
        }
        var catalogNode = Environment.GetEnvironmentVariable("TS_APPS_CATALOG_NODE")?.Trim();
        if (config.PeersFile is not null && !config.IsLocalDev && string.IsNullOrEmpty(catalogNode))
        {
            throw new InvalidOperationException("Set TS_APPS_CATALOG_NODE when TS_APPS_DOMAIN and TS_PEERS_FILE are configured outside TS_LOCAL_DEV.");
        }

        services.AddSingleton(AppMerchantPayments.Configure(origins, local));
        services.AddSingleton(static provider =>
        {
            var server = provider.GetRequiredService<ServerConfig>();
            var peers = provider.GetRequiredService<PeerDiscovery>();
            var region = DatabaseRegions.NormalizeRegion(server.Region) ?? "";
            return new AppRegions(region, server.Node, () =>
            [
                new AppRegionMember(region, server.Node, true),
                .. peers.GetPeers().Select(peer => new AppRegionMember(
                    DatabaseRegions.NormalizeRegion(peer.Region) ?? "", peer.Node, peers.IsReachable(peer.Node))),
            ]);
        });
        services.AddSingleton<AppPeerTransport>();
        services.AddSingleton<ForwardAppRequest>(static provider => provider.GetRequiredService<AppPeerTransport>().ForwardAsync);
        services.AddSingleton<PublishFirstRelease>(static provider => provider.GetRequiredService<AppPeerTransport>().PublishAsync);
        services.AddSingleton<PullAppRelease>(static provider => provider.GetRequiredService<AppPeerTransport>().PullReleaseAsync);
        services.AddApplicationHosting(new HostingDatabase(SystemStore.SystemDb, true), origins);
        services.AddSingleton<ResolveAppDatabase>(static provider =>
        {
            var store = provider.GetRequiredService<SystemStore>();
            var config = provider.GetRequiredService<ServerConfig>();
            var coordinator = provider.GetRequiredService<ReplicationCoordinator>();
            return async (key, name, ct) => await store.GetDatabaseByNameAsync(key.ProjectId, name, ct) switch
            {
                DatabaseInfo database when database.ProjectId == key.ProjectId && database.Name == name
                    && !database.IsPlatform && !PlatformIdentity.IsSystemDatabase(key.ProjectId, name)
                    && DatabaseRegions.AllowsRegion(database.Regions, config.Region) =>
                    await EnsureDatabaseReadyAsync(coordinator, database, SystemStore.ProjectDbKey(key.ProjectId, name), ct),
                DatabaseInfo or SystemNotFound => HostingError.Invalid("Choose an available project database in this region."),
                SystemStorageError => HostingError.Storage(),
            };
        });
        services.AddSingleton<ProjectAppFiles>();
        services.AddSingleton(static provider => provider.GetRequiredService<ProjectAppFiles>().Bind());
        services.AddSingleton<IServerInitializer, AppHostInitializer>();
        services.AddSingleton<ReserveAppStorage>(static provider =>
        {
            var store = provider.GetRequiredService<SystemStore>();
            var billing = provider.GetRequiredService<BillingStore>();
            return async (projectId, growth, ct) => await store.GetProjectAsync(projectId, ct) switch
            {
                ProjectInfo project => await billing.ReserveStorageAsync(project.OwnerId, growth, 0, ct) switch
                {
                    StorageReservation reservation => new AppReservation(reservation),
                    PlanLimitExceeded => new HostingError(402, "plan_limit_exceeded", "Application storage limit reached."),
                    BillingStorageError => HostingError.Storage(),
                },
                SystemNotFound => HostingError.Missing(),
                SystemStorageError => HostingError.Storage(),
            };
        });
        return services;
    }

    internal static void UseHostedApps(this WebApplication app)
    {
        if (app.Services.GetService<AppOrigins>() is not { } origins)
        {
            return;
        }

        var limiter = app.Services.GetRequiredService<LocalRateLimiter>();
        app.Use(async (context, next) =>
        {
            var request = context.Request;
            if (request.Path.StartsWithSegments(AppPeerTransport.Prefix, StringComparison.Ordinal, out var target))
            {
                await context.RequestServices.GetRequiredService<AppPeerTransport>().ReceiveAsync(context, target);
                return;
            }
            var host = request.Host.Host;
            if (!origins.Owns(host) || host.TrimEnd('.').Equals("localhost", StringComparison.OrdinalIgnoreCase))
            {
                await next(context);
                return;
            }
            if (origins.Resolve(host) is not { } key)
            {
                context.Response.StatusCode = 404;
                return;
            }
            if (AppWeb.IsAsset(request))
            {
                await next(context);
                return;
            }

            var account = request.Path.StartsWithSegments("/_auth") && HttpMethods.IsPost(request.Method);
            var client = LocalRateLimiter.ClientKey(context.Connection.RemoteIpAddress);
            var decision = account ? limiter.Acquire("app-auth:" + client, limiter.Limit)
                : limiter.Acquire("apps:" + client, RequestsPerClient) switch
                {
                    RateLimitAllowed => limiter.Acquire($"app:{key.Id}:{client}", RequestsPerClientAndApp),
                    RateLimitExceeded exceeded => (RateLimitDecision)exceeded,
                };
            await (decision switch
            {
                RateLimitAllowed => context.RequestServices.GetRequiredService<AppWeb>().HandleAsync(context, key),
                RateLimitExceeded exceeded => RejectAsync(context, exceeded),
            });
        });
    }

    private static async ValueTask<AppLocationResult> EnsureDatabaseReadyAsync(
        ReplicationCoordinator coordinator, DatabaseInfo database, string engineKey, CancellationToken ct)
    {
        var gate = coordinator.CheckReadGate(engineKey) switch
        {
            GateOpen open => (ReadGateOutcome)open,
            GateStale stale => stale,
            GateCatchingUp => await coordinator.PassReadGateAsync(engineKey, ct),
            GateUnavailable unavailable => unavailable,
        };
        return gate switch
        {
            GateOpen or GateStale => new AppDatabaseLocation(database.Id, engineKey, database.Regions),
            GateCatchingUp or GateUnavailable => HostingError.Storage(),
        };
    }

    private static Task RejectAsync(HttpContext context, RateLimitExceeded exceeded)
    {
        context.Response.Headers.RetryAfter = Math.Ceiling(exceeded.RetryAfter.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        return RequestAuth.ErrorResult(429, "rate_limited", "Too many requests.").ExecuteAsync(context);
    }
}
