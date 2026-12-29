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
        services.AddSingleton<CertificateChecks>();
        var domain = Environment.GetEnvironmentVariable("TS_APPS_DOMAIN")?.Trim().TrimEnd('.').ToLowerInvariant();
        var file = Environment.GetEnvironmentVariable("TS_APP_ROUTES_FILE");
        if (!string.IsNullOrEmpty(file) && (string.IsNullOrEmpty(domain) || !Path.IsPathFullyQualified(file)))
        {
            throw new InvalidOperationException("Set TS_APPS_DOMAIN and use an absolute path for TS_APP_ROUTES_FILE.");
        }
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

        if (!string.IsNullOrEmpty(file))
        {
            services.AddCloudflareCustomHostnames(config);
            services.AddSingleton<HostedCertificates>();
            services.AddSingleton(static sp => sp.GetRequiredService<HostedCertificates>().Create());
            services.AddAppDomains();
            services.AddSingleton(sp => new AppRoutes(file, publicHost, domain,
                sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<AppRoutes>>(), sp.GetRequiredService<AppDomainRoutes>()));
            services.AddHostedService(sp => sp.GetRequiredService<AppRoutes>());
        }
        services.AddSingleton<AppServingGate>();
        services.AddSingleton<AppRouteCurrent>(sp =>
        {
            var routes = sp.GetService<AppRoutes>();
            var gate = sp.GetRequiredService<AppServingGate>();
            return async (key, request, ct) =>
                (origins.Owns(request.Host)
                    || routes?.Resolve(request.Host, request.PathBase + request.Path, out _) is { } match
                        && match.Key == key && match.Prefix == request.PathBase)
                && await gate.CheckAsync(key.ProjectId, ct) == AppServing.Allowed;
        });
        services.AddSingleton(sp => AppMerchantPayments.Configure(
            origins,
            local,
            config.IsLocalDev,
            sp.GetService<AppRoutes>(),
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton(new AppAuthSecret(System.Security.Cryptography.HMACSHA256.HashData(config.MasterKey, "terrascale:app-auth:v1"u8)));
        if (int.TryParse(Environment.GetEnvironmentVariable("TS_APP_AUTH_MIN_REFRESH_SECONDS"), out var floor) && floor is > 0 and < AppAuthClients.MinRefreshLifetime)
        {
            services.AddSingleton(new AppAuthLimits(floor, Math.Min(floor, AppAuthClients.MinRefreshIdle)));
        }

        services.AddApplicationHosting(new HostingDatabase(SystemStore.SystemDb, true), origins);
        services.AddHostedService<AppAuthSweeper>();
        services.AddHostedService<AppAuthBackchannel>();
        services.AddSingleton<ResolveAuthBranding>(static provider => provider.GetRequiredService<AuthPageStore>().BrandingAsync);
        services.AddSingleton<ResolveAppDatabase>(static provider =>
        {
            var store = provider.GetRequiredService<SystemStore>();
            var config = provider.GetRequiredService<ServerConfig>();
            return async (key, name, ct) => await store.GetDatabaseByNameAsync(key.ProjectId, name, ct) switch
            {
                DatabaseInfo database when database.ProjectId == key.ProjectId && database.Name == name
                    && !database.IsPlatform && !PlatformIdentity.IsProtectedDatabase(key.ProjectId, name)
                    && !IsTenantDatabase(database) && !database.IsStrong
                    && DatabaseRegions.AllowsRegion(database.Regions, config.Region) =>
                    new AppDatabaseLocation(database.Id, SystemStore.ProjectDbKey(key.ProjectId, name)),
                DatabaseInfo { IsStrong: true } => HostingError.Invalid("Hosted apps cannot use a strongly or regionally consistent database yet. Reach it through the HTTP API or an SDK."),
                DatabaseInfo or SystemNotFound => HostingError.Invalid("Choose an available project database in this region."),
                SystemStorageError => HostingError.Storage(),
            };
        });
        services.AddSingleton<AppPersonalDatabases>();
        services.AddSingleton<CheckPersonalAppDatabase>(static provider => provider.GetRequiredService<AppPersonalDatabases>().CheckAsync);
        services.AddSingleton<ResolvePersonalAppDatabase>(static provider => provider.GetRequiredService<AppPersonalDatabases>().ResolveAsync);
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
                ProjectInfo project => await billing.ReserveStorageAsync(project.OwnerId, project.Id, growth, 0, ct) switch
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

        var routes = app.Services.GetService<AppRoutes>();
        var assets = app.Services.GetRequiredService<DashboardAssets>();
        var limiter = app.Services.GetRequiredService<LocalRateLimiter>();
        var gate = app.Services.GetRequiredService<AppServingGate>();
        app.Use((context, next) =>
        {
            var request = context.Request;
            AppKey? key;
            var mount = "";
            var known = false;
            if (TryGetOwnedAppHost(request.Host, origins, out var host))
            {
                key = origins.Resolve(host);
                known = key is not null;
            }
            else if (routes is not null)
            {
                var hostSpan = ExtractHostSpan(request.Host, out var hasPort);
                var trimmed = hostSpan.TrimEnd('.');
                if (routes.IsPlatform(trimmed))
                {
                    return next(context);
                }

                host = NormalizeHost(request.Host, hostSpan, trimmed, hasPort);
                var match = routes.Resolve(host, request.Path.Value ?? "/", out known);
                key = match?.Key;
                mount = match?.Prefix ?? "";
            }
            else
            {
                return next(context);
            }

            if (known && AppWeb.IsAsset(request, assets))
            {
                return next(context);
            }
            if (key is null)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return Task.CompletedTask;
            }
            if (mount.Length != 0)
            {
                request.PathBase = new PathString(mount);
                var path = request.Path.Value![mount.Length..];
                request.Path = new PathString(path.Length == 0 ? "/" : path);
            }

            var account = request.Path.StartsWithSegments("/_auth") && HttpMethods.IsPost(request.Method)
                && request.Path.Value is not ("/_auth/token" or "/_auth/revoke" or "/_auth/introspect" or "/_auth/userinfo");
            var client = LocalRateLimiter.ClientKey(context.Connection.RemoteIpAddress);
            var decision = account ? limiter.Acquire("app-auth:" + client, limiter.Limit)
                : limiter.Acquire("apps:" + client, RequestsPerClient) switch
                {
                    RateLimitAllowed => limiter.Acquire($"app:{key.Id}:{client}", RequestsPerClientAndApp),
                    RateLimitExceeded exceeded => (RateLimitDecision)exceeded,
                };
            return decision switch
            {
                RateLimitAllowed => ServeAsync(context, key, gate),
                RateLimitExceeded exceeded => RejectAsync(context, exceeded),
            };
        });
    }

    private static async Task ServeAsync(HttpContext context, AppKey key, AppServingGate gate)
    {
        var serving = await gate.CheckAsync(key.ProjectId, context.RequestAborted);
        await (serving == AppServing.Allowed
            ? context.RequestServices.GetRequiredService<AppWeb>().HandleAsync(context, key)
            : AppServingGate.RejectAsync(context, serving));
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

    private static ReadOnlySpan<char> ExtractHostSpan(HostString hostString, out bool hasPort)
    {
        var value = hostString.Value;
        if (string.IsNullOrEmpty(value))
        {
            hasPort = false;
            return ReadOnlySpan<char>.Empty;
        }

        var span = value.AsSpan();
        if (span[0] == '[')
        {
            var close = span.IndexOf(']');
            if (close > 0)
            {
                hasPort = close + 1 < span.Length;
                return span[..(close + 1)];
            }

            hasPort = false;
            return span;
        }

        var colon = span.IndexOf(':');
        if (colon >= 0)
        {
            var portSpan = span[(colon + 1)..];
            if (!portSpan.IsEmpty && IsAsciiDigits(portSpan))
            {
                hasPort = true;
                return span[..colon];
            }
        }

        hasPort = false;
        return span;
    }

    private static string NormalizeHost(HostString hostString, ReadOnlySpan<char> hostSpan, ReadOnlySpan<char> trimmed, bool hasPort)
    {
        var needsLower = false;
        for (var i = 0; i < trimmed.Length; i++)
        {
            if (char.IsUpper(trimmed[i]))
            {
                needsLower = true;
                break;
            }
        }

        if (!hasPort && !needsLower && trimmed.Length == hostSpan.Length)
        {
            return hostString.Value ?? string.Empty;
        }

        if (!needsLower)
        {
            return new string(trimmed);
        }

        if (trimmed.Length <= 256)
        {
            Span<char> lower = stackalloc char[trimmed.Length];
            var written = trimmed.ToLowerInvariant(lower);
            if (written >= 0)
            {
                return new string(lower[..written]);
            }
        }

        return new string(trimmed).ToLowerInvariant();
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
