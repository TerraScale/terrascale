using System.Globalization;
using TerraScale.Hosting;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Tenancy;
using TerraScale.Server.Infrastructure;
using TerraScale.Ui.Runtime;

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

        services.AddSingleton(AppMerchantPayments.Configure(origins, local));
        services.AddApplicationHosting(new HostingDatabase(SystemStore.SystemDb, true), origins);
        services.AddSingleton<ResolveAuthBranding>(static provider => provider.GetRequiredService<AuthPageStore>().BrandingAsync);
        services.AddSingleton<ResolveAppDatabase>(static provider =>
        {
            var store = provider.GetRequiredService<SystemStore>();
            var config = provider.GetRequiredService<ServerConfig>();
            return async (key, name, ct) => await store.GetDatabaseByNameAsync(key.ProjectId, name, ct) switch
            {
                DatabaseInfo database when database.ProjectId == key.ProjectId && database.Name == name
                    && !database.IsPlatform && !PlatformIdentity.IsProtectedDatabase(key.ProjectId, name)
                    && !IsTenantDatabase(database)
                    && DatabaseRegions.AllowsRegion(database.Regions, config.Region) =>
                    new AppDatabaseLocation(database.Id, SystemStore.ProjectDbKey(key.ProjectId, name)),
                DatabaseInfo or SystemNotFound => HostingError.Invalid("Choose an available project database in this region."),
                SystemStorageError => HostingError.Storage(),
            };
        });
        services.AddSingleton<AppRegistrationJob>(static provider => provider.GetRequiredService<PersonalTenants>().RegistrationJobAsync);
        services.AddSingleton<AppUserSignedIn>(static provider => provider.GetRequiredService<PersonalTenants>().HostedUserSignedIn);
        services.AddSingleton<ProjectAppFiles>();
        services.AddSingleton(static provider => provider.GetRequiredService<ProjectAppFiles>().Bind());
        services.AddSingleton<IServerInitializer, AppHostInitializer>();
        services.AddHostedService<AppQueueWorker>();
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
        app.Use((context, next) =>
        {
            var request = context.Request;
            if (!TryGetOwnedAppHost(request.Host, origins, out var host))
            {
                return next(context);
            }

            if (origins.Resolve(host) is not { } key)
            {
                context.Response.StatusCode = 404;
                return Task.CompletedTask;
            }

            if (AppWeb.IsAsset(request, context.RequestServices.GetRequiredService<DashboardAssets>()))
            {
                return next(context);
            }

            var account = request.Path.StartsWithSegments("/_auth") && HttpMethods.IsPost(request.Method);
            var client = LocalRateLimiter.ClientKey(context.Connection.RemoteIpAddress);
            var decision = account ? limiter.Acquire("app-auth:" + client, limiter.Limit)
                : limiter.Acquire("apps:" + client, RequestsPerClient) switch
                {
                    RateLimitAllowed => limiter.Acquire($"app:{key.Id}:{client}", RequestsPerClientAndApp),
                    RateLimitExceeded exceeded => (RateLimitDecision)exceeded,
                };
            return decision switch
            {
                RateLimitAllowed => context.RequestServices.GetRequiredService<AppWeb>().HandleAsync(context, key),
                RateLimitExceeded exceeded => RejectAsync(context, exceeded),
            };
        });
    }

    private static bool TryGetOwnedAppHost(HostString hostString, AppOrigins origins, out string host)
    {
        var value = hostString.Value;
        if (string.IsNullOrEmpty(value) || value[0] == '[')
        {
            host = string.Empty;
            return false;
        }

        var span = value.AsSpan();
        var colon = span.IndexOf(':');
        if (colon >= 0)
        {
            var portSpan = span[(colon + 1)..];
            if (portSpan.IsEmpty || !IsAsciiDigits(portSpan))
            {
                host = string.Empty;
                return false;
            }

            span = span[..colon];
        }

        if (!origins.OwnsSpan(span) || span.TrimEnd('.').Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            host = string.Empty;
            return false;
        }

        host = colon >= 0 ? hostString.Host : value;
        return true;
    }

    private static bool IsAsciiDigits(ReadOnlySpan<char> value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (!char.IsAsciiDigit(value[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsTenantDatabase(DatabaseInfo database) =>
        database.Tenant is not null
        || database.Name.StartsWith(TenantIdentity.DatabasePrefix, StringComparison.Ordinal);

    private static Task RejectAsync(HttpContext context, RateLimitExceeded exceeded)
    {
        context.Response.Headers.RetryAfter = Math.Ceiling(exceeded.RetryAfter.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        return RequestAuth.ErrorResult(429, "rate_limited", "Too many requests.").ExecuteAsync(context);
    }
}
