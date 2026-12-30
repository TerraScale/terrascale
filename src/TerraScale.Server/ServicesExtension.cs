using System.Net;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Sentry;
using Sentry.Extensions.Logging;
using TerraScale.Dashboard;
using TerraScale.Docs;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Razor;
using TerraScale.Engine;
using TerraScale.Landing;
using TerraScale.Server.Features.Memory;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Auth.Mfa;
using TerraScale.Server.Features.Auth.OAuth;
using TerraScale.Server.Features.Backups;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.ContainerDeployments;
using TerraScale.Server.Features.Containers;
using TerraScale.Server.Features.DashboardPreferences;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Databases.SchemaVersions;
using TerraScale.Server.Features.Discovery;
using TerraScale.Server.Features.Files;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Features.Health;
using TerraScale.Server.Features.Hosting;
using TerraScale.Server.Features.Live;
using TerraScale.Server.Features.Local;
using TerraScale.Server.Features.Mcp;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Features.Realtime;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Features.Tenancy;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Features.Webhooks;
using TerraScale.Server.Infrastructure;
using TerraScale.Server.Infrastructure.Mail;
using TerraScale.Storage;
using TerraScale.Ui;
using TerraScale.Ui.Components;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server;

public static partial class ServicesExtension
{
    private const string TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.ffffff'Z' ";

    extension(WebApplicationBuilder builder)
    {
        public WebApplicationBuilder AddTerraScaleHost(ServerConfig config, SecurityConfig security)
        {
            ArgumentNullException.ThrowIfNull(config);
            ArgumentNullException.ThrowIfNull(security);
            ThreadPool.GetMinThreads(out var curWorker, out var curIo);
            var minThreads = Math.Max(16, Environment.ProcessorCount * 8);
            ThreadPool.SetMinThreads(Math.Max(curWorker, minThreads), Math.Max(curIo, minThreads));
            builder.WebHost.UseStaticWebAssets();
            builder.WebHost.ConfigureKestrel(options =>
            {
                options.AddServerHeader = false;
                options.CloseConnectionsAfterDrain();
                options.Limits.MaxRequestBodySize = RequestBodyLimits.GlobalBytes;
                options.Limits.Http2.MaxStreamsPerConnection = 1024;
                options.Limits.Http2.InitialConnectionWindowSize = 4 * 1024 * 1024;
                options.Limits.Http2.InitialStreamWindowSize = 1024 * 1024;
                if (config.LocalServer is { AnyAddress: false })
                {
                    options.Listen(IPAddress.Loopback, config.Port, static listenOptions => listenOptions.Protocols = HttpProtocols.Http1);
                }
                else
                {
                    options.ListenAnyIP(config.Port, static listenOptions => listenOptions.Protocols = HttpProtocols.Http1);
                }

                if (config.InternalPort is { } internalPort)
                {
                    ConfigureInternalListener(options, config.InternalBind ?? "0.0.0.0", internalPort);
                }

                if (config.UnixSocket is { Length: > 0 } unixSocket)
                {
                    PrepareUnixSocketPath(unixSocket);
                    options.ListenUnixSocket(unixSocket, listenOptions => listenOptions.Protocols = HttpProtocols.Http1);
                }

                if (config.UnixH2Socket is { Length: > 0 } unixH2Socket)
                {
                    PrepareUnixSocketPath(unixH2Socket);
                    options.ListenUnixSocket(unixH2Socket, listenOptions => listenOptions.Protocols = HttpProtocols.Http2);
                }
            });
            var unixSockets = CollectUnixSockets(config);
            if (unixSockets.Length > 0)
            {
                builder.Services.AddHostedService(sp => new UnixSocketPermissionsService(
                    unixSockets,
                    sp.GetRequiredService<IHostApplicationLifetime>(),
                    sp.GetRequiredService<ILogger<UnixSocketPermissionsService>>()));
            }

            builder.Services.Configure<FormOptions>(options => options.MultipartBodyLengthLimit =
                Math.Max(Hosting.AppPlatformLimits.MaxAssetBundleBytes, RequestBodyLimits.UploadBytes(security.MaxObjectBytes)));
            builder.Services.AddSingleton<ShutdownConnections>();
            builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(18));
            return builder;
        }

        public WebApplicationBuilder AddTerraScaleTelemetry(ServerConfig config, TrustedProxies? trustedProxies = null)
        {
            ArgumentNullException.ThrowIfNull(config);
            var telemetry = TelemetryConfig.FromEnvironment();
            if (telemetry.TracesSampleRate <= 0)
            {
                AppContext.SetSwitch("Microsoft.AspNetCore.Hosting.SuppressActivityOpenTelemetryData", true);
            }

            var proxies = trustedProxies ?? TrustedProxies.FromEnvironment();
            builder.Services.AddSingleton(telemetry);
            builder.Services.AddSingleton(proxies);
            builder.Services.Configure<ForwardedHeadersOptions>(options =>
            {
                options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
                proxies.Apply(options);
            });
            ConfigureLogging(builder);
            if (telemetry.IsEnabled)
            {
                var scrubber = new SentryEventScrubber(accessor: null, config: config);
                var sentryHandle = SentrySdk.Init(options =>
                {
                    options.Dsn = telemetry.Dsn;
                    options.Environment = telemetry.Environment;
                    options.Release = telemetry.Release;
                    options.ServerName = config.Node;
                    options.SendDefaultPii = false;
                    options.EnableLogs = true;
                    options.TracesSampleRate = telemetry.TracesSampleRate;
                    options.DiagnosticLevel = SentryLevel.Warning;
                    options.SetBeforeSend(scrubber.BeforeSend);
                    options.SetBeforeSendTransaction(scrubber.BeforeSendTransaction);
                    options.SetBeforeBreadcrumb(scrubber.BeforeBreadcrumb);
                    options.SetBeforeSendLog(SentryEventScrubber.BeforeSendLog);
                });
                builder.Services.AddHostedService(_ => new SentryShutdownService(sentryHandle));
                builder.Logging.AddSentry(options =>
                {
                    options.InitializeSdk = false;
                    options.EnableLogs = true;
                    options.MinimumBreadcrumbLevel = LogLevel.Information;
                    options.MinimumEventLevel = LogLevel.Error;
                    options.AddLogEntryFilter(static (category, _, eventId, _) =>
                        eventId.Id == CrashBarrier.UnhandledEventId
                        && string.Equals(category, typeof(CrashBarrier).FullName, StringComparison.Ordinal));
                });
            }

            return builder;
        }
    }

    extension(IServiceCollection services)
    {
        public IServiceCollection AddTerraScaleCore(ServerConfig config, SecurityConfig security, ProductionConfigValid productionConfig)
        {
            ArgumentNullException.ThrowIfNull(config);
            ArgumentNullException.ThrowIfNull(security);
            services.AddSingleton(config);
            services.AddSingleton(security);
            services.AddSingleton(TimeProvider.System);
            services.AddHttpClient();
            var defaultIndexMaxRows = DefaultIndexWorker.ReadMaxRows();
            services.AddSingleton(sp => NodeRetirement.Restore(new DocumentEngine(config.DataDirectory, sp.GetRequiredService<TimeProvider>(), config.Node)
            {
                DefaultIndexMaxRows = defaultIndexMaxRows,
            }, config.DataDirectory));
            services.AddHostedService(sp => new TerraScaleStartupService(
                productionConfig,
                sp.GetRequiredService<MailConfig>(),
                sp.GetRequiredService<IReadOnlyList<IMailTransport>>(),
                sp.GetServices<IServerInitializer>(),
                sp,
                sp.GetRequiredService<IHostApplicationLifetime>(),
                sp.GetRequiredService<ILoggerFactory>()));
            services.AddSingleton(MemoryMarks.FromEnvironment());
            services.AddSingleton<DatabaseMemoryGuard>();
            services.AddHostedService(static sp => sp.GetRequiredService<DatabaseMemoryGuard>());
            services.AddHostedService(sp => new WalCheckpointWorker(
                sp.GetRequiredService<DocumentEngine>(),
                WalCheckpointWorker.ReadInterval(),
                sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<ILogger<WalCheckpointWorker>>()));
            services.AddTerraScaleReplication(config);
            services.AddSingleton<CryptoService>();
            services.AddSingleton<AuthCache>();
            services.AddServerInitializer<AuthLedger>();
            services.AddServerInitializer<RevokedCredentials>();
            services.AddHostedService<RevokedCredentialSweeper>();
            services.AddServerInitializer<AuthFailures>();
            services.AddSingleton<AuthReuseMonitor>();
            services.AddHostedService(static sp => sp.GetRequiredService<AuthReuseMonitor>());
            services.AddServerInitializer<SystemStore>();
            if (config.LocalServer is { } local)
            {
                services.AddSingleton(local);
                services.AddServerInitializer<LocalServerSeed>();
            }

            services.AddSingleton(TenantAuthorityConfig.FromEnvironment());
            services.AddSingleton<TenantAuthority>();
            services.AddSingleton<TenantAuthorityClient>();
            services.AddSingleton<TenantAuthorityDatabases>();
            services.AddSingleton<TenantAudit>();
            services.AddSingleton<TenantRemoval>();
            services.AddSingleton<TenantSchemaPublisher>();
            services.AddServerInitializer<TenantCatalog>();
            services.AddServerInitializer<PersonalTenantJobs>();
            services.AddServerInitializer<DashboardPreferencesStore>();
            services.AddSingleton<PersonalTenants>();
            services.AddSingleton<PersonalProvisioning>();
            services.AddHostedService<PersonalTenantWorker>();
            services.AddServerInitializer<SchemaTemplateStore>();
            services.AddSingleton<SchemaRolloutService>();
            services.AddServerInitializer<SchemaRolloutJobStore>();
            services.AddSingleton<SchemaRolloutJobs>();
            services.AddSingleton<RegionalSchemaRunner>();
            services.AddHostedService<SchemaRolloutJobWorker>();
            services.AddSingleton<DashboardPreferencesAccess>();
            services.AddHostedService<DashboardMigrationWorker>();
            services.AddServerInitializer<FileCatalogStore>();
            services.AddSingleton<FileObjectService>();
            services.AddHostedService<FileStorageWorker>();
            services.AddSingleton<EdgeReadToken>();
            services.AddHttpClient(CloudflarePurgeQueue.HttpClientName);
            services.AddSingleton<EdgeHandouts>().AddSingleton<CloudflarePurgeQueue>();
            services.AddHostedService(static sp => sp.GetRequiredService<CloudflarePurgeQueue>());
            services.AddServerInitializer<ReadCacheDependencies>();
            services.AddSingleton<ReadResponseCache>();
            services.AddSingleton<TenantDatabaseActivation>();
            services.AddSingleton<TenantReadView>();
            services.AddSingleton<DatabaseAccess>().AddSingleton<LargeWriteAdmission>().AddSingleton<LargeWriteTurns>();
            services.AddSingleton<TransactionTickets>();
            services.AddSingleton<DatabaseRouteAccess>();
            services.AddSingleton<DatabaseCatchUp>();
            services.TryAddSingleton<DiscoverySnapshotCache>();
            services.AddSingleton<StartupWarmup>();
            services.AddHostedService(static sp => sp.GetRequiredService<StartupWarmup>());
            services.AddSingleton(sp => new ReadinessProbe(
                sp.GetRequiredService<ServerConfig>(),
                sp.GetRequiredService<DocumentEngine>(),
                sp.GetRequiredService<IHostApplicationLifetime>(),
                sp.GetRequiredService<ILogger<ReadinessProbe>>(),
                sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<AuthLedger>(),
                sp.GetRequiredService<StartupWarmup>(),
                sp.GetRequiredService<PlatformBootstrap>(),
                sp.GetRequiredService<PlanSeedWorker>(),
                sp.GetService<ObjectStoreHealthProbe>(),
                sp.GetService<ReplicationCoordinator>()));
            services.AddFunctionCapacity();
            return services;
        }

        public IServiceCollection AddTerraScaleHttp(ServerConfig config)
        {
            ArgumentNullException.ThrowIfNull(config);
            services.ConfigureHttpJsonOptions(options =>
            {
                options.SerializerOptions.TypeInfoResolver = new DefaultJsonTypeInfoResolver();
                options.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
            });
            services.AddTerraScaleCors(config);
            services.AddTerraScaleEndpoints(options =>
            {
                options.Title = "TerraScale";
                options.Version = "terrascale";
                options.ScalarRoute = "/api/docs";
                options.PublicUrl = config.PublicUrl;
                var apiDocsTitle = options.Title.EndsWith(" API", StringComparison.OrdinalIgnoreCase)
                    ? $"{options.Title} Reference"
                    : $"{options.Title} API Reference";
                var canonicalUrl = $"{config.PublicUrl.TrimEnd('/')}/{options.ScalarRoute.Trim('/')}/";
                options.RenderScalarHeadAsync = (context, cancellationToken) =>
                    context.RequestServices.GetRequiredService<RazorFragmentRenderer>().RenderAsync<ApiDocsHead>(
                        DashboardResponses.Parameters(
                            (nameof(ApiDocsHead.Title), apiDocsTitle),
                            (nameof(ApiDocsHead.CanonicalUrl), canonicalUrl)),
                        cancellationToken);
                options.RenderScalarHeaderAsync = (context, cancellationToken) =>
                    context.RequestServices.GetRequiredService<RazorFragmentRenderer>().RenderAsync<ApiDocsHeader>(
                        DashboardResponses.Parameters(
                            (nameof(ApiDocsHeader.SignedIn), DashboardSdkFactory.SessionToken(context) is not null)),
                        cancellationToken);
            });
            return services;
        }

        public IServiceCollection AddTerraScaleProjects()
        {
            services.AddSingleton<Features.Projects.InternalProjectHelper>();
            services.AddServerInitializer<ProjectTeamStore>();
            services.AddServerInitializer<AuditStore>();
            return services;
        }

        public IServiceCollection AddTerraScaleAuth(ServerConfig config)
        {
            services.AddSingleton<FileLinks>().AddSingleton<ObjectUploader>().AddSingleton<RequestAuth>();
            services.AddServerInitializer<AuthStore>();
            services.AddSingleton<InternalOAuthHelper>();
            services.AddSingleton<FeatureGateStore>();
            services.AddSingleton<PlatformProductAccess>();
            services.AddSingleton<IDashboardProducts>(static services => services.GetRequiredService<PlatformProductAccess>());
            services.AddSingleton<FeatureGateAccess>();
            services.AddSingleton<AuthPageStore>();
            services.AddServerInitializer<MfaStore>();
            services.AddServerInitializer<TerraScale.Server.Features.Auth.Passkeys.PasskeyStore>();
            services.AddSingleton<AccountExportBuilder>();
            services.AddSingleton<AccountStepUp>();
            services.AddServerInitializer<DeletedAccounts>();
            services.AddHostedService<DeletedAccountSweeper>();
            services.AddSingleton<AccountTakeoverRecovery>();
            services.AddSingleton<MemberCredentialOffboarding>();
            services.AddSingleton<MemberRemovalPlanner>();
            services.AddSingleton<CredentialAuthors>();
            services.AddServerInitializer<MemberRemovalSweeper>();
            services.AddHostedService(static sp => sp.GetRequiredService<MemberRemovalSweeper>());
            services.AddServerInitializer<OidcKeyService>();
            services.AddTerraScaleOAuthServer(config);
            services.AddSingleton<PlatformBootstrap>();
            services.AddHostedService(static sp => sp.GetRequiredService<PlatformBootstrap>());
            services.AddSingleton<SocialAuthAdapter>();
            services.AddSingleton<AuthEmailService>();
            services.AddSingleton<AuthCleanupWorker>();
            services.AddHostedService(static sp => sp.GetRequiredService<AuthCleanupWorker>());
            return services;
        }

        public IServiceCollection AddTerraScaleBilling()
        {
            services.TryAddSingleton<ProjectDatabaseCounters>();
            services.TryAddSingleton<StorageMeter>();
            services.AddServerInitializer<BillingStore>();
            services.AddSingleton<StripeAdapter>();
            services.AddSingleton<TerraScale.Server.Features.Billing.Providers.PlatformPaymentProviders>();
            services.AddSingleton<StripeCustomerSync>();
            services.AddSingleton<CheckoutGate>();
            services.AddSingleton<DeletedAccountBilling>();
            services.AddSingleton<BillingEmailService>();
            services.AddSingleton<PlanSeedWorker>();
            services.AddHostedService(static sp => sp.GetRequiredService<PlanSeedWorker>());
            services.AddHostedService<BillingEventIndexWorker>();
            services.AddHostedService<StripeReconcileWorker>();
            services.AddHostedService<StripeUsageWorker>();
            return services;
        }

        public IServiceCollection AddTerraScaleObjectStorage() =>
            services.AddTerraScaleObjectStorage(StorageConfig.FromEnvironment());

        public IServiceCollection AddTerraScaleObjectStorage(StorageConfig config)
        {
            ArgumentNullException.ThrowIfNull(config);
            services.AddSingleton(config);
            services.AddMeteredObjectStore();
            services.AddSingleton<SnapshotStreamCodec>();
            services.AddSingleton<ObjectStoreHealthProbe>();
            services.TryAddSingleton<SignedFileUrls>();
            return services;
        }

        public IServiceCollection AddTerraScalePlatformEvents()
        {
            services.AddSingleton<PlatformEventBus>();
            return services;
        }

        public IServiceCollection AddTerraScaleBackups()
        {
            services.TryAddSingleton(static sp => BackupConfig.FromEnvironment(sp.GetRequiredService<ServerConfig>()));
            return AddBackupServices(services);
        }

        public IServiceCollection AddTerraScaleBackups(BackupConfig config)
        {
            ArgumentNullException.ThrowIfNull(config);
            services.TryAddSingleton(config);
            return AddBackupServices(services);
        }

        public IServiceCollection AddTerraScaleTiering()
        {
            services.TryAddSingleton(static sp => TieredStorageConfig.FromEnvironment(sp.GetRequiredService<StorageConfig>()));
            return AddTieringServices(services);
        }

        public IServiceCollection AddTerraScaleTiering(TieredStorageConfig config)
        {
            ArgumentNullException.ThrowIfNull(config);
            services.TryAddSingleton(config);
            return AddTieringServices(services);
        }

        public IServiceCollection AddTerraScaleWebhooks()
        {
            services.TryAddSingleton(static _ => WebhookConfig.FromEnvironment());
            return AddWebhookServices(services);
        }

        public IServiceCollection AddTerraScaleWebhooks(WebhookConfig config)
        {
            ArgumentNullException.ThrowIfNull(config);
            services.TryAddSingleton(config);
            return AddWebhookServices(services);
        }

        public IServiceCollection AddTerraScaleSecurity()
        {
            services.AddSingleton<LocalRateLimiter>();
            services.AddSingleton<OAuthConsentTokens>();
            return services;
        }

        public IServiceCollection AddTerraScaleCors(ServerConfig config)
        {
            ArgumentNullException.ThrowIfNull(config);
            if (config.AllowedOrigins.Count == 0)
            {
                return services;
            }

            services.AddCors(options => options.AddPolicy(HttpHardeningMiddleware.CorsPolicyName, policy => policy
                .WithOrigins([.. config.AllowedOrigins])
                .AllowAnyHeader()
                .AllowAnyMethod()
                .WithExposedHeaders(HttpHardeningMiddleware.ExposedHeaders)
                .SetPreflightMaxAge(TimeSpan.FromMinutes(10))));
            return services;
        }

        public IServiceCollection AddTerraScaleReplication(ServerConfig config)
        {
            ArgumentNullException.ThrowIfNull(config);
            services.AddSingleton(ReplicationConfig.Load(config));
            services.AddSingleton<PeerAuth>();
            services.AddSingleton<ReplicationWireMetrics>();
            services.AddSingleton<PeerDiscovery>();
            services.AddSingleton<UnreplicatedWaitLimiter>();
            services.AddSingleton<PeerHttpClient>().AddSingleton<FleetKeyAccess>();
            services.AddSingleton<RegionProxyClient>();
            services.AddSingleton<ReplicatedBlobSync>();
            services.AddSingleton(OpLogCompactionConfig.Load());
            services.AddSingleton<OpLogCompactionReport>().AddSingleton<CascadeSplitReport>();
            services.AddSingleton<ReplicationCoordinator>();
            services.AddSingleton<ReplicationLatencyTracker>();
            services.AddSingleton<IServerInitializer>(static sp => sp.GetRequiredService<ReplicationLatencyTracker>());
            services.AddHostedService<ReplicationBackgroundService>();
            services.AddHostedService<ReplicationBacklogWorker>();
            services.AddHostedService<OpLogCompactionWorker>();
            services.AddHostedService(sp => new DefaultIndexWorker(
                sp.GetRequiredService<DocumentEngine>(),
                DefaultIndexWorker.ReadStartDelay(),
                DefaultIndexWorker.ReadMaxRows(),
                sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<ILogger<DefaultIndexWorker>>()));
            return services;
        }

        public IServiceCollection AddTerraScaleAnalytics()
        {
            services.TryAddSingleton(static sp => AnalyticsConfig.FromEnvironment(sp.GetRequiredService<ServerConfig>()));
            return AddAnalyticsServices(services);
        }

        public IServiceCollection AddTerraScaleAnalytics(AnalyticsConfig config)
        {
            ArgumentNullException.ThrowIfNull(config);
            services.TryAddSingleton(config);
            return AddAnalyticsServices(services);
        }

        public IServiceCollection AddTerraScaleRealtime()
        {
            services.TryAddSingleton(static _ => RealtimeConfig.FromEnvironment());
            services.TryAddSingleton<RealtimeAdmission>();
            services.TryAddSingleton<ChangeStreamHub>();
            return services;
        }

        public IServiceCollection AddTerraScaleRealtime(RealtimeConfig config)
        {
            ArgumentNullException.ThrowIfNull(config);
            services.TryAddSingleton(config);
            services.TryAddSingleton<RealtimeAdmission>();
            services.TryAddSingleton<ChangeStreamHub>();
            return services;
        }

        public IServiceCollection AddTerraScaleLive() => services.AddTerraScaleLive(LiveConfig.FromEnvironment());

        public IServiceCollection AddTerraScaleLive(LiveConfig config)
        {
            ArgumentNullException.ThrowIfNull(config);
            services.TryAddSingleton(config);
            services.TryAddSingleton(static sp => BuildLiveCapability(sp.GetRequiredService<LiveConfig>()));
            services.TryAddSingleton<LiveRegistry>();
            services.TryAddSingleton<LiveUsageMeter>();
            services.TryAddSingleton<LiveGateway>();
            return services;
        }

        public IServiceCollection AddTerraScaleMail()
        {
            var mailConfig = MailConfig.FromEnvironment();
            services.AddSingleton(mailConfig);
            services.AddHttpClient(CloudflareMailTransport.HttpClientName);
            services.AddSingleton<CloudflareMailTransport>();
            services.AddSingleton<SmtpMailTransport>();
            services.AddSingleton<CaptureMailTransport>();
            services.AddSingleton<IReadOnlyList<IMailTransport>>(sp => BuildMailTransports(sp, mailConfig));
            services.AddSingleton<MailTransportRouter>();
            services.AddSingleton<IMailTransport>(static sp => sp.GetRequiredService<MailTransportRouter>());
            services.AddSingleton<RazorSliceMailRenderer>();
            services.AddSingleton<IMailRenderer>(static sp => sp.GetRequiredService<RazorSliceMailRenderer>());
            services.AddServerInitializer<MailOutboxStore>();
            services.AddSingleton<MailOutbox>();
            services.AddHostedService(static sp => sp.GetRequiredService<MailOutbox>());
            services.AddSingleton<AuthMailContent>();
            services.AddSingleton<AuthEmailRequests>();
            services.AddHostedService(static sp => sp.GetRequiredService<AuthEmailRequests>());
            return services;
        }

        public IServiceCollection AddTerraScaleServerDashboard(ServerConfig config, SecurityConfig security)
        {
            ArgumentNullException.ThrowIfNull(config);
            ArgumentNullException.ThrowIfNull(security);
            var hostingEnabled = services.Any(static descriptor => descriptor.ServiceType == typeof(TerraScale.Hosting.AppOrigins));
            var containersEnabled = services.Any(static descriptor => descriptor.ServiceType == typeof(ContainerReleases));
            var containerUsageEnabled = services.Any(static descriptor => descriptor.ServiceType == typeof(ContainerUsageStore));
            var channelsEnabled = services.Any(static descriptor => descriptor.ServiceType == typeof(TerraScale.Server.Features.Channels.ChannelHub));
            var options = DashboardOptions.ForLoopback(
                config.Port,
                config.PublicUrl,
                PlatformIdentity.ProjectId,
                config.Google.IsConfigured,
                config.GitHub.IsConfigured,
                config.PaymentProviders.AnyConfigured(config.Stripe),
                security.MaxObjectBytes) with
            {
                HostingEnabled = hostingEnabled,
                ContainersEnabled = containersEnabled,
                ContainerUsageEnabled = containerUsageEnabled,
                ChannelsEnabled = channelsEnabled,
            };
            services.AddSingleton<DashboardBookmarkTarget>(ReplicationBookmarkMiddleware.ResolveTargetDatabase);
            services.AddTerraScaleUi(options);
            services.AddTerraScaleDashboard(options);
            services.AddTerraScaleDocs();
            services.AddTerraScaleLanding();
            services.AddSingleton<IDashboardLiveSource, ServerDashboardLiveSource>();
            services.AddSingleton<IAuthPageProtector, AuthPageProtector>();
            services.AddSingleton<IOAuthConsentBridge, ServerOAuthConsentBridge>();
            services.AddServerInitializer<ServerPlatformLoginPageCache>();
            return services;
        }

        private IServiceCollection AddServerInitializer<T>()
            where T : class, IServerInitializer
        {
            services.TryAddSingleton<T>();
            services.AddSingleton<IServerInitializer>(static sp => sp.GetRequiredService<T>());
            return services;
        }
    }

    extension(WebApplication app)
    {
        public WebApplication UseTerraScalePipeline(ServerConfig config)
        {
            ArgumentNullException.ThrowIfNull(config);
            var timeProvider = app.Services.GetRequiredService<TimeProvider>();
            app.UseForwardedHeaders();
            app.UseWebSockets();
            app.UseTerraScaleRequestIdentity(() => FastRequestId.NewString(timeProvider.GetUtcNow().ToUnixTimeMilliseconds()), null);
            app.UseMiddleware<CrashBarrier>();
            app.UseWebSockets();
            app.UseHostedApps();
            app.UseMiddleware<HttpHardeningMiddleware>().UseMiddleware<FileLinkCorsMiddleware>();
            app.UseMiddleware<StaticAssetVersionMiddleware>();
            app.UseRouting().UseMcpOperationGuard();
            if (config.AllowedOrigins.Count > 0)
            {
                app.UseCors(HttpHardeningMiddleware.CorsPolicyName);
            }

            app.UseMiddleware<RequestMetricsMiddleware>();
            app.UseMiddleware<LocalRateLimiterMiddleware>();
            app.UseMiddleware<CookieCsrfMiddleware>();
            app.UseTerraScaleMcp();
            app.UseMiddleware<DatabaseRegionProxyMiddleware>().UseMiddleware<LargeWriteAdmissionMiddleware>();
            app.UseMiddleware<Features.UserPools.UserPoolMiddleware>();
            var registry = app.Services.GetService<ContainerRegistry>() is not null
                || (app.Services.GetRequiredService<ContainerAuthorityConfig>().Node is { } authority
                    && app.Services.GetRequiredService<ReplicationConfig>().NodeId != authority);
            if (registry)
            {
                app.UseMiddleware<RegistryAuthentication>();
            }
            app.UseMiddleware<ContainerAuthorityMiddleware>();
            app.UseMiddleware<PlatformProductMiddleware>();
            app.UseMiddleware<RequestQuotaGuard>();
            if (registry)
            {
                app.UseMiddleware<RegistryMiddleware>();
            }
            app.UseMiddleware<ReplicationBookmarkMiddleware>().UseMiddleware<BodyLoginMiddleware>();
            app.UseMiddleware<CollectionVisibilityMiddleware>();
            app.UseMiddleware<LiveWriterMiddleware>();
            app.UseMiddleware<FileRouteGate>();
            app.UseMiddleware<ThresholdCompressionMiddleware>();
            var oidcKeys = app.Services.GetRequiredService<OidcKeyService>();
            var appBuilder = (IApplicationBuilder)app;
            appBuilder.Properties["__AuthenticationMiddlewareSet"] = true;
            app.Use(next =>
            {
                var oauthBranch = appBuilder.New();
                oauthBranch.Use(oauthNext => context => InvokeOAuthPrefixAsync(context, oidcKeys, oauthNext));
                oauthBranch.UseAuthentication();
                oauthBranch.Run(next);
                var oauthPipeline = oauthBranch.Build();
                return context => IsOAuthPath(context.Request.Path.Value)
                    ? oauthPipeline(context)
                    : next(context);
            });
            return app;
        }
    }

    private static IServiceCollection AddBackupServices(IServiceCollection services)
    {
        services.TryAddSingleton<BackupStore>();
        services.TryAddSingleton(static sp => new BackupObjectStorage(
            sp.GetRequiredService<ObjectStoreClient>(),
            sp.GetRequiredService<StorageConfig>(),
            sp.GetRequiredService<BackupConfig>(),
            sp.GetRequiredService<TimeProvider>()));
        services.AddServerInitializer<BackupService>();
        services.AddHostedService<BackupSchedulerWorker>();
        return services;
    }

    private static IServiceCollection AddTieringServices(IServiceCollection services)
    {
        services.TryAddSingleton<BackupStore>();
        services.TryAddSingleton<TieredStorageStore>();
        services.TryAddSingleton<PrefixPurgeStore>();
        services.TryAddSingleton<LiveDatabasePin>();
        services.AddServerInitializer<TieredStorageService>();
        services.AddHostedService<TieredEvictionWorker>();
        return services;
    }

    private static IServiceCollection AddWebhookServices(IServiceCollection services)
    {
        services.TryAddSingleton<WebhookSsrfGuard>();
        services.TryAddSingleton<WebhookSigner>();
        services.AddServerInitializer<WebhookStore>();
        services.TryAddSingleton<WebhookTakeover>();
        services.TryAddSingleton<WebhookDispatcher>();
        services.TryAddSingleton<WebhookEventBridge>();
        services.TryAddSingleton<WebhookService>();
        services.AddHostedService(static sp => sp.GetRequiredService<WebhookDispatcher>());
        services.AddHostedService(static sp => sp.GetRequiredService<WebhookEventBridge>());
        return services;
    }

    private static List<IMailTransport> BuildMailTransports(IServiceProvider sp, MailConfig config)
    {
        var list = new List<IMailTransport>(2);
        if (config.HasLiveProvider)
        {
            if (string.Equals(config.PrimaryProvider, "smtp", StringComparison.OrdinalIgnoreCase))
            {
                if (config.Smtp.Enabled)
                {
                    list.Add(sp.GetRequiredService<SmtpMailTransport>());
                }

                if (config.Cloudflare.Enabled)
                {
                    list.Add(sp.GetRequiredService<CloudflareMailTransport>());
                }
            }
            else
            {
                if (config.Cloudflare.Enabled)
                {
                    list.Add(sp.GetRequiredService<CloudflareMailTransport>());
                }

                if (config.Smtp.Enabled)
                {
                    list.Add(sp.GetRequiredService<SmtpMailTransport>());
                }
            }
        }
        else if (config.CaptureEnabled)
        {
            list.Add(sp.GetRequiredService<CaptureMailTransport>());
        }

        return list;
    }

    private static IServiceCollection AddAnalyticsServices(IServiceCollection services)
    {
        services.TryAddSingleton<MetricsAggregator>();
        services.TryAddSingleton<ProjectDatabaseCounters>();
        services.TryAddSingleton<StorageMeter>();
        services.TryAddSingleton<AnalyticsStore>();
        services.TryAddSingleton<AnalyticsRollupStore>();
        services.AddSingleton<IServerInitializer>(static sp => sp.GetRequiredService<AnalyticsRollupStore>());
        services.TryAddSingleton<AnalyticsPeerClient>();
        services.TryAddSingleton<AnalyticsCluster>();
        services.TryAddSingleton<AnalyticsPublisher>();
        services.TryAddSingleton<MetricsFlushWorker>();
        services.AddHostedService(static sp => sp.GetRequiredService<MetricsFlushWorker>());
        return services;
    }

    private static LiveCapability BuildLiveCapability(LiveConfig config) => new(
        config.Enabled,
        LiveCapability.DefaultProtocol,
        config.Enabled ? config.MaxQueriesPerStream : 0,
        config.Enabled ? config.MaxRowsPerQuery : 0,
        LiveCapability.DefaultFormats,
        LiveCapability.DefaultConsistency);

    private static void ConfigureLogging(WebApplicationBuilder builder)
    {
        var logging = builder.Logging;
        logging.ClearProviders();
        if (builder.Environment.IsDevelopment())
        {
            logging.AddSimpleConsole(options =>
            {
                options.SingleLine = true;
                options.IncludeScopes = true;
                options.UseUtcTimestamp = true;
                options.TimestampFormat = TimestampFormat;
            });
        }
        else
        {
            logging.AddJsonConsole(options =>
            {
                options.IncludeScopes = true;
                options.UseUtcTimestamp = true;
                options.TimestampFormat = TimestampFormat.TrimEnd();
            });
        }

        logging.SetMinimumLevel(LogLevel.Information);
        logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.None);
        logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
        logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Information);
    }

    private static bool IsOAuthPath(string? path) =>
        path is { Length: >= 6 }
        && path.StartsWith("/oauth", StringComparison.OrdinalIgnoreCase)
        && (path.Length == 6 || path[6] == '/');

    private static Task InvokeOAuthPrefixAsync(HttpContext context, OidcKeyService oidcKeys, RequestDelegate next)
    {
        if (HttpMethods.IsPost(context.Request.Method) && context.Request.Path == "/oauth/consent")
        {
            context.Response.Redirect("/oauth/authorize", permanent: false, preserveMethod: true);
            return Task.CompletedTask;
        }

        return InvokeOAuthReloadAndNextAsync(context, oidcKeys, next);
    }

    private static async Task InvokeOAuthReloadAndNextAsync(HttpContext context, OidcKeyService oidcKeys, RequestDelegate next)
    {
        await oidcKeys.ReloadIfStaleAsync(context.RequestAborted);
        await next(context);
    }
}
