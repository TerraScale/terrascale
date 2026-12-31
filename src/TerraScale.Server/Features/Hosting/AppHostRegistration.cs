using Microsoft.Extensions.DependencyInjection.Extensions;
using TerraScale.Hosting;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Functions;
using TerraScale.Server.Features.Hosting.AppCalls;
using TerraScale.Server.Features.Hosting.Background;
using TerraScale.Server.Features.Hosting.Data;
using TerraScale.Server.Features.Hosting.Edge;
using TerraScale.Server.Features.Hosting.Edge.Assets;
using TerraScale.Server.Features.Hosting.Edge.Cache;
using TerraScale.Server.Features.Hosting.Edge.Proxy;
using TerraScale.Server.Features.Hosting.Edge.Sockets;
using TerraScale.Server.Features.Hosting.Files;
using TerraScale.Server.Features.Hosting.Identity;
using TerraScale.Server.Features.Hosting.Management;
using TerraScale.Server.Features.Hosting.Metrics;
using TerraScale.Server.Features.Hosting.Outbound;
using TerraScale.Server.Features.Hosting.Queues;
using TerraScale.Server.Features.Hosting.Rooms;
using TerraScale.Server.Features.Hosting.Secrets;
using TerraScale.Server.Features.Hosting.SharedAssets;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Features.Tenancy;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting;

internal interface IAppHostingFeature
{
    void Register(IServiceCollection services, ServerConfig config);
}

internal sealed class AppHostInitializer(HostingSchema schema) : IServerInitializer
{
    public async ValueTask<StartupOutcome> InitializeServerAsync(CancellationToken cancellationToken) =>
        await schema.InitializeAsync(cancellationToken) switch
        {
            HostingSuccess => new StartupReady(),
            HostingError error => new StartupFailed("Application hosting", error.Message),
        };
}

internal sealed class LazyAppEdgeInvoker(IServiceProvider services, Type concreteType) : IAppEdgeInvoker
{
    private readonly Lazy<IAppEdgeInvoker> inner = new(
        () => (IAppEdgeInvoker)services.GetRequiredService(concreteType),
        LazyThreadSafetyMode.ExecutionAndPublication);

    public System.Text.Json.JsonElement Describe(AppEdgeRequest request, AppUploadForm? form = null) =>
        inner.Value.Describe(request, form);

    public ValueTask<AppCallResult> InvokeAsync(AppEdgeRequest request, AppTrigger trigger, AppCall call, CancellationToken cancellationToken) =>
        inner.Value.InvokeAsync(request, trigger, call, cancellationToken);

    public ValueTask<AppCallResult> InvokeCurrentAsync(
        AppKey key, AppTrigger trigger, AppCaller? user, AppTenant? tenant, AppCall call, CancellationToken cancellationToken) =>
        inner.Value.InvokeCurrentAsync(key, trigger, user, tenant, call, cancellationToken);

    public ValueTask RespondAsync(AppEdgeRequest request, AppCallResult result, CancellationToken cancellationToken) =>
        inner.Value.RespondAsync(request, result, cancellationToken);

    public ValueTask<bool> StillAllowedAsync(AppEdgeRequest request, CancellationToken cancellationToken) =>
        inner.Value.StillAllowedAsync(request, cancellationToken);

    public ValueTask<string?> RevocationReasonAsync(AppEdgeRequest request, CancellationToken cancellationToken) =>
        inner.Value.RevocationReasonAsync(request, cancellationToken);
}

internal sealed class DefaultAppReleaseSelector(AppReleaseCache cache) : IAppReleaseSelector
{
    public ValueTask<AppReleaseLookupResult> SelectAsync(
        AppKey key,
        string? previewVersion,
        string visitor,
        AppTenant? tenant,
        CancellationToken cancellationToken) =>
        cache.GetCurrentAsync(key, cancellationToken);
}

internal sealed class NoOpAppResponseCache : IAppResponseCache
{
    public ValueTask<bool> TryServeAsync(AppEdgeRequest request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(false);

    public void Store(AppEdgeRequest request, AppCallOutput output)
    {
    }
}

internal static class AppHostRegistration
{
    internal static IServiceCollection AddHostedApps(this IServiceCollection services, ServerConfig config)
    {
        services.AddSingleton<CertificateChecks>();
        services.AddHostedService<Queues.AppRemovalWorker>();
        var domain = Environment.GetEnvironmentVariable("TS_APPS_DOMAIN")?.Trim().TrimEnd('.').ToLowerInvariant();
        var file = Environment.GetEnvironmentVariable("TS_APP_ROUTES_FILE");
        if (string.IsNullOrEmpty(domain) && config.LocalServer is not null)
        {
            domain = "localhost";
        }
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

        AppPlatformHosts.Validate(config);
        services.AddCloudflareCustomHostnames(config);
        services.AddSingleton<HostedCertificates>();
        services.AddSingleton(static sp => sp.GetRequiredService<HostedCertificates>().Create());
        services.AddAppDomains();
        services.AddSingleton(sp => new AppRoutes(
            file,
            publicHost,
            domain,
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<AppRoutes>>(),
            sp.GetRequiredService<AppDomainRoutes>()));
        if (!string.IsNullOrEmpty(file))
        {
            services.AddHostedService(static sp => sp.GetRequiredService<AppRoutes>());
        }

        services.AddSingleton<AppServingGate>();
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

        services.AddSingleton<HostingSchemaDefinition>(static _ => AppSecretStore.Definitions);
        services.AddSingleton<HostingSchemaDefinition>(static _ => AppSecretStore.PreviewDefinitions);
        services.AddSingleton<HostingSchemaDefinition>(static _ => AppJobStore.Definitions);
        services.AddSingleton<HostingSchemaDefinition>(static _ => AppTickStore.Definitions);
        services.AddSingleton<HostingSchemaDefinition>(static _ => AppAlertRuleStore.Definitions);
        services.AddSingleton<HostingSchemaDefinition>(static _ => AppAlertStateStore.Definitions);

        services.AddApplicationHosting(new HostingDatabase(SystemStore.SystemDb, true), origins);
        services.AddHttpClient(TerraScaleOAuth.HttpClientName, static client => client.Timeout = TimeSpan.FromSeconds(12))
            .ConfigurePrimaryHttpMessageHandler(static () => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        services.AddSingleton<TerraScaleOAuth>();
        services.AddSingleton<TerraScaleSignIn>(static sp => sp.GetRequiredService<TerraScaleOAuth>().HandleAsync);
        AddPlatformServices(services, config);

        services.AddHostedService<AppAuthSweeper>();
        services.AddHostedService<AppAuthBackchannel>();
        services.AddSingleton<ResolveAuthBranding>(static provider => provider.GetRequiredService<AuthPageStore>().BrandingAsync);
        services.AddSingleton<ResolveAppDatabase>(static provider =>
        {
            var store = provider.GetRequiredService<SystemStore>();
            var serverConfig = provider.GetRequiredService<ServerConfig>();
            return async (key, name, ct) => await store.GetDatabaseByNameAsync(key.ProjectId, name, ct) switch
            {
                DatabaseInfo db when !DatabaseReadiness.IsReady(db) => new HostingError(409, DatabaseReadiness.Code, DatabaseReadiness.Message),
                DatabaseInfo database when database.ProjectId == key.ProjectId && database.Name == name
                    && !database.IsPlatform && !PlatformIdentity.IsHiddenDatabase(key.ProjectId, name)
                    && !IsTenantDatabase(database) && !database.IsStrong
                    && DatabaseRegions.AllowsRegion(database.Regions, serverConfig.Region) =>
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
        services.AddSingleton<IServerInitializer, AppHostInitializer>();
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
        services.AddSingleton<AppEdgeHostRouteHandler>(static sp =>
        {
            var web = sp.GetRequiredService<AppWeb>();
            return (context, match, ct) => web.HandleHostRouteAsync(context, match.AuthKey, match.Key, match.Tenant, ct);
        });

        RegisterAssemblyHostingFeatures(services, config);
        WirePostFeatureDelegates(services);
        return services;
    }

    private static void AddPlatformServices(IServiceCollection services, ServerConfig config)
    {
        services.AddSingleton(AppEgressPolicy.FromEnvironment(config.IsProduction));
        services.AddSingleton(static sp => new OutboundGuard(
            sp.GetRequiredService<AppEgressPolicy>(),
            () => FunctionsApiRegistration.PeerNetworks(sp.GetRequiredService<PeerDiscovery>())));
        services.AddSingleton<ClientCertificates>();
        services.AddSingleton<IAppOutbound>(static sp => new AppOutbound(
            sp.GetRequiredService<OutboundGuard>(),
            sp.GetRequiredService<IAppSecrets>(),
            sp.GetRequiredService<ClientCertificates>().LeaseAsync,
            sp.GetRequiredService<TimeProvider>())
        {
            Accounts = sp.GetRequiredService<Abuse.AppAbuseAccounts>(),
        });
        services.AddSingleton(static sp => new AppLogStream(sp.GetRequiredService<TimeProvider>(),
            allowLog: sp.GetRequiredService<Abuse.AppAbuseAccounts>().AllowLog));
        services.AddSingleton<HttpFetchModule>();

        services.AddSingleton<CryptoModule>();

        services.AddSingleton(new AppSecretCipher(config.MasterKey));
        services.AddSingleton<AppSecretStore>();
        services.AddSingleton<IAppSecrets>(static sp => sp.GetRequiredService<AppSecretStore>());
        services.AddSingleton<SecretsModule>();

        services.AddSingleton<AppTenants>();
        services.AddSingleton<AppTenancyGate>();
        services.AddSingleton<AppPinStore>();
        services.AddSingleton<IServerInitializer>(static sp => sp.GetRequiredService<AppPinStore>());
        services.AddSingleton<AuthModule>();

        services.AddSingleton<AppUploadTarget>();
        services.AddSingleton<AppBlobs>();
        services.AddSingleton<IAppBlobs>(static sp => sp.GetRequiredService<AppBlobs>());
        services.AddSingleton<FilesModule>();

        services.AddSingleton<AppDataTargets>();
        services.AddSingleton<AppDataAccess>();
        services.AddSingleton<DbReads>();
        services.AddSingleton<DbWrites>();
        services.AddSingleton<DbTransactions>();
        services.AddSingleton<DbModule>();

        services.AddSingleton<AppNativeQueues>();
        services.AddSingleton<AppQueuePeer>();
        services.AddSingleton<AppQueueReceiver>();
        services.AddSingleton<QueuesModule>();
        services.AddSingleton<AppJobStore>();
        services.AddSingleton<AppTickStore>();
        services.AddSingleton<JobsModule>();

        services.AddSingleton(new RoomOptions());
        services.AddSingleton<RoomMetrics>();
        services.AddSingleton(static sp => new AppRooms(
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<RoomOptions>(),
            sp.GetRequiredService<RoomMetrics>()));
        services.AddSingleton<IAppRooms>(static sp => sp.GetRequiredService<AppRooms>());
        services.AddSingleton(static sp =>
        {
            var releases = sp.GetRequiredService<AppReleaseStore>();
            return AppRoomKnownApps.FromAsync(
                async (key, ct) => await releases.GetAsync(key, ct).ConfigureAwait(false) switch
                {
                    AppReleaseAppRecord => true,
                    HostingError => false,
                },
                sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<RoomOptions>());
        });
        services.AddSingleton<AppRoomRelay>();
        services.AddHostedService(static sp => sp.GetRequiredService<AppRoomRelay>());
        services.AddSingleton<RealtimeModule>();

        services.AddSingleton(sp => new WasmtimeModules(sp.GetServices<IAppHostModule>(), config.DataDirectory, sp.GetRequiredService<TimeProvider>(),
            new WasmtimeEngineOptions
            {
                EnableExceptionProfile = Environment.GetEnvironmentVariable(
                    config.LocalServer is null ? "TS_APP_WASM_EXCEPTIONS" : "TERRASCALE_LOCAL_WASM_EXCEPTIONS") != "0"
            }));
        services.AddSingleton<AppModuleCompile>(static sp => sp.GetRequiredService<WasmtimeModules>().Compile);
        services.AddSingleton<ResolvePaymentTenant>(static sp =>
        {
            var tenants = sp.GetRequiredService<AppTenants>();
            return async (authKey, userId, tenantId, ct) =>
                await tenants.FromIdAsync(authKey.ProjectId, tenantId, ct) switch
                {
                    AppTenant tenant when await tenants.IsMemberAsync(authKey, userId, tenantId, ct) => tenant,
                    AppTenant => new PaymentMembershipLost(),
                    AppTenantMissing => new PaymentTenantUnavailable(),
                    HostingError error => error,
                };
        });
        services.AddSingleton<PaymentAuthority>();
        services.AddSingleton<RoutePaymentConfirmation>(static sp => sp.GetRequiredService<PaymentAuthority>().RouteAsync);
        services.AddSingleton<InvokeAppPayment>(static sp =>
        {
            var invoker = sp.GetRequiredService<IAppEdgeInvoker>();
            return (key, user, tenant, call, ct) => invoker.InvokeCurrentAsync(key, AppTrigger.Payment, user, tenant, call, ct);
        });

        services.AddSingleton<ResolveAppLimits>(static sp =>
        {
            var store = sp.GetRequiredService<SystemStore>();
            var billing = sp.GetRequiredService<BillingStore>();
            return (projectId, ct) => ResolveProjectAppLimitsAsync(store, billing, projectId, ct);
        });

        services.TryAddSingleton(sp => new AppAssetStage(
            sp.GetRequiredService<IAppBlobs>(),
            new AppAssetOptions { CacheDirectory = Path.Combine(config.DataDirectory, "asset-cache") },
            sp.GetRequiredService<ILogger<AppAssetStage>>(),
            sp.GetRequiredService<AppReleaseStore>(),
            sp.GetRequiredService<AppReleaseCache>()));
        services.TryAddSingleton(AppProxyOptions.Default);
        services.AddHostedService<AppInstanceStopper>();
        services.TryAddSingleton<AppSocketHub>();
        services.AddHostedService(static sp => sp.GetRequiredService<AppSocketHub>());
        services.TryAddSingleton(new AppCacheOptions());
        services.TryAddSingleton<AppCacheMetrics>();
        services.TryAddSingleton<AppCachePurgeCall>();
        services.TryAddSingleton(static sp => new AppCacheRelay(
            sp.GetRequiredService<AppResponseCache>(),
            sp.GetRequiredService<PeerDiscovery>(),
            sp.GetRequiredService<ReplicationConfig>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<AppCacheRelay>>(),
            sp.GetRequiredService<AppRoomKnownApps>().IsKnownAsync,
            sp.GetRequiredService<AppCacheOptions>()));
        services.AddHostedService(static sp => sp.GetRequiredService<AppCacheRelay>());

        services.TryAddSingleton<AppBlobSweeper>();
        services.AddHostedService<AppBlobSweepService>();
        services.TryAddSingleton<AppDeletionService>();
        services.TryAddSingleton<AppLogPeerClient>();
        services.TryAddSingleton<AppLogGatherer>();

        services.TryAddSingleton(new BackgroundOptions());
        services.TryAddSingleton(new BackgroundWebLoad(0));
        services.TryAddSingleton<IBackgroundAppSource, BackgroundAppSource>();
        services.TryAddSingleton<IBackgroundCluster, BackgroundClusterAdapter>();
        services.TryAddSingleton<IBackgroundQueueSource, BackgroundQueueAdapter>();
        services.TryAddSingleton<IBackgroundTenancy, BackgroundTenancyAdapter>();
        services.TryAddSingleton<IBackgroundReleaseResolver, BackgroundReleaseResolverAdapter>();
        services.TryAddSingleton<IBackgroundInvoker, BackgroundInvokerAdapter>();
        services.AddHostedService<BackgroundHostedService>();
    }

    private static void WirePostFeatureDelegates(IServiceCollection services)
    {
        services.TryAddSingleton<DescribeAppSharedAssets>(static sp =>
        {
            var mounts = sp.GetService<SharedAssetMounts>();
            return mounts is null
                ? static (_, _) => new Dictionary<string, string>(StringComparer.Ordinal)
                : (key, manifest) => mounts.Describe(manifest, key.ProjectId);
        });

        var existingPreflight = services.LastOrDefault(static d => d.ServiceType == typeof(AppPreflight));
        if (existingPreflight is not null && HasService(services, typeof(DescribeManifest)))
        {
            services.AddSingleton<AppPreflight>(sp =>
            {
                var basePreflight = existingPreflight.ImplementationFactory is { } factory
                    ? (AppPreflight)factory(sp)
                    : (existingPreflight.ImplementationInstance as AppPreflight
                        ?? (static (_, _) => ValueTask.FromResult<HostingResult>(new HostingSuccess())));
                var describe = sp.GetRequiredService<DescribeManifest>();
                return async (source, ct) =>
                {
                    if (await basePreflight(source, ct).ConfigureAwait(false) is HostingError error)
                    {
                        return error;
                    }

                    return await describe.DescribeAndStoreAsync(source, ct).ConfigureAwait(false);
                };
            });
        }
    }

    private static async ValueTask<AppPlanLimits> ResolveProjectAppLimitsAsync(
        SystemStore store,
        BillingStore billing,
        string projectId,
        CancellationToken cancellationToken)
    {
        if (PlatformIdentity.IsPlatformProject(projectId))
        {
            return PlanLimits.PlatformAppLimits;
        }

        switch (await billing.GetProjectPlanOverrideAsync(projectId, cancellationToken).ConfigureAwait(false))
        {
            case ProjectPlanOverrideInfo overrideInfo:
                return string.Equals(overrideInfo.PlanSlug, BillingStore.PlatformPlanSlug, StringComparison.Ordinal)
                    ? PlanLimits.PlatformAppLimits
                    : overrideInfo.Limits.ToAppPlanLimits();
            case BillingNotFound:
                break;
            case BillingStorageError:
                return PlanLimits.DefaultAppLimits;
        }

        var projectOutcome = await store.GetProjectAsync(projectId, cancellationToken).ConfigureAwait(false);
        return projectOutcome switch
        {
            ProjectInfo { IsPlatform: true } => PlanLimits.PlatformAppLimits,
            ProjectInfo project => await billing.ReadAccountBillingAsync(project.OwnerId, cancellationToken).ConfigureAwait(false) switch
            {
                AccountBilling { IsPlatformOwner: true } => PlanLimits.PlatformAppLimits,
                AccountBilling account when string.Equals(account.Effective.Slug, BillingStore.PlatformPlanSlug, StringComparison.Ordinal) => PlanLimits.PlatformAppLimits,
                AccountBilling account => account.Effective.Limits.ToAppPlanLimits(),
                BillingNotFound or BillingStorageError => PlanLimits.DefaultAppLimits,
            },
            SystemNotFound or SystemStorageError => PlanLimits.DefaultAppLimits,
        };
    }

    private static void RegisterAssemblyHostingFeatures(IServiceCollection services, ServerConfig config)
    {
        var types = typeof(AppHostRegistration).Assembly
            .GetTypes()
            .Where(static t => t is { IsClass: true, IsAbstract: false, IsGenericTypeDefinition: false })
            .OrderBy(static t => t.FullName, StringComparer.Ordinal)
            .ToArray();

        for (var i = 0; i < types.Length; i++)
        {
            var type = types[i];
            if (typeof(IAppHostingFeature).IsAssignableFrom(type)
                && Activator.CreateInstance(type, nonPublic: true) is IAppHostingFeature feature)
            {
                feature.Register(services, config);
            }
        }

        Type[] multiContracts =
        [
            typeof(IAppHostModule),
            typeof(IAppEdgeStage),
            typeof(IAppDirective),
            typeof(IAppCallObserver),
        ];

        Type[] singleContracts =
        [
            typeof(IAppEdgeInvoker),
            typeof(IAppReleaseSelector),
            typeof(IAppResponseCache),
        ];

        for (var i = 0; i < types.Length; i++)
        {
            var type = types[i];
            if (type == typeof(DefaultAppReleaseSelector)
                || type == typeof(NoOpAppResponseCache)
                || type == typeof(LazyAppEdgeInvoker))
            {
                continue;
            }

            for (var c = 0; c < multiContracts.Length; c++)
            {
                var contract = multiContracts[c];
                if (contract.IsAssignableFrom(type) && !HasContractImplementation(services, contract, type))
                {
                    services.TryAddSingleton(type);
                    var concrete = type;
                    services.AddSingleton(contract, sp => sp.GetRequiredService(concrete));
                }
            }

            for (var c = 0; c < singleContracts.Length; c++)
            {
                var contract = singleContracts[c];
                if (contract.IsAssignableFrom(type) && !HasService(services, contract))
                {
                    services.TryAddSingleton(type);
                    var concrete = type;
                    if (contract == typeof(IAppEdgeInvoker))
                    {
                        services.AddSingleton<IAppEdgeInvoker>(sp => new LazyAppEdgeInvoker(sp, concrete));
                    }
                    else
                    {
                        services.AddSingleton(contract, sp => sp.GetRequiredService(concrete));
                    }
                }
            }
        }

        services.TryAddSingleton<IAppReleaseSelector, DefaultAppReleaseSelector>();
        services.TryAddSingleton<IAppResponseCache, NoOpAppResponseCache>();
    }

    private static bool HasService(IServiceCollection services, Type serviceType)
    {
        for (var i = 0; i < services.Count; i++)
        {
            if (services[i].ServiceType == serviceType)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasContractImplementation(IServiceCollection services, Type contract, Type implementation)
    {
        for (var i = 0; i < services.Count; i++)
        {
            var descriptor = services[i];
            if (descriptor.ServiceType == contract && descriptor.ImplementationType == implementation)
            {
                return true;
            }
        }

        return false;
    }

    internal static void UseHostedApps(this WebApplication app)
    {
        if (app.Services.GetService<AppOrigins>() is null)
        {
            return;
        }

        app.UseMiddleware<AppEdgeMiddleware>();
    }

    private static bool IsTenantDatabase(DatabaseInfo database) =>
        database.Tenant is not null
        || database.Name.StartsWith(TenantIdentity.DatabasePrefix, StringComparison.Ordinal);
}
