using System.IO.Compression;
using System.Net;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using System.Text.Json.Serialization.Metadata;
using TerraScale.Dashboard;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Auth.Mfa;
using TerraScale.Server.Features.Backups;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Health;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Features.Webhooks;
using TerraScale.Server.Infrastructure;
using TerraScale.Server.Infrastructure.Mail;
using TerraScale.Server.Infrastructure.ObjectStorage;

var config = ServerConfig.FromEnvironment();
var security = SecurityConfig.FromEnvironment();
var productionConfig = ProductionConfigValidator.Validate(config, TrustedProxies.FromEnvironment().TrustAll);
if (ProductionConfigFailure(productionConfig) is { } productionFailure)
{
    throw new InvalidOperationException(productionFailure);
}

var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});
builder.WebHost.UseStaticWebAssets();
builder.AddTerraScaleTelemetry(config);
builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = RequestBodyLimits.GlobalBytes;
    options.Listen(IPAddress.Any, config.Port);
    if (config.InternalPort is { } internalPort)
    {
        ListenInternal(options, config.InternalBind ?? "0.0.0.0", internalPort);
    }
});
builder.Services.Configure<FormOptions>(options => options.MultipartBodyLengthLimit = RequestBodyLimits.UploadBytes(security.MaxObjectBytes));
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(25));

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.TypeInfoResolver = new DefaultJsonTypeInfoResolver();
    options.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
});
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.Providers.Add<BrotliCompressionProvider>();
    options.Providers.Add<GzipCompressionProvider>();
    options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(["text/event-stream", "image/svg+xml"]);
});
builder.Services.Configure<BrotliCompressionProviderOptions>(options => options.Level = CompressionLevel.Fastest);
builder.Services.Configure<GzipCompressionProviderOptions>(options => options.Level = CompressionLevel.Fastest);

builder.Services.AddSingleton(config);
builder.Services.AddSingleton(security);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(sp => new DocumentEngine(config.DataDirectory, sp.GetRequiredService<TimeProvider>(), config.Node));
builder.Services.AddHostedService(sp => new WalCheckpointWorker(
    sp.GetRequiredService<DocumentEngine>(),
    WalCheckpointWorker.ReadInterval(),
    sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<ILogger<WalCheckpointWorker>>()));
builder.Services.AddSingleton<CryptoService>();
builder.Services.AddSingleton<SystemStore>();
builder.Services.AddSingleton<FileBlobStore>();
builder.Services.AddSingleton<ProjectTeamStore>();
builder.Services.AddSingleton<AuditStore>();
builder.Services.AddSingleton<RequestAuth>();
builder.Services.AddSingleton<DatabaseAccess>();
builder.Services.AddSingleton<AuthStore>();
builder.Services.AddSingleton<MfaStore>();
builder.Services.AddSingleton<AccountExportBuilder>();
builder.Services.AddSingleton<MemberCredentialOffboarding>();
builder.Services.AddSingleton<OidcKeyService>();
builder.Services.AddSingleton<SocialAuthAdapter>();
builder.Services.AddSingleton<BillingStore>();
builder.Services.AddSingleton<StripeAdapter>();
builder.Services.AddSingleton<BillingEmailService>();
builder.Services.AddSingleton(sp => new ReadinessProbe(
    sp.GetRequiredService<ServerConfig>(),
    sp.GetRequiredService<DocumentEngine>(),
    sp.GetRequiredService<IHostApplicationLifetime>(),
    sp.GetRequiredService<ILogger<ReadinessProbe>>(),
    sp.GetRequiredService<TimeProvider>(),
    sp.GetService<S3HealthProbe>()));

builder.Services.AddHttpClient();
builder.Services.AddTerraScaleObjectStorage();
builder.Services.AddTerraScalePlatformEvents();
builder.Services.AddTerraScaleBackups();
builder.Services.AddTerraScaleTiering();
builder.Services.AddTerraScaleWebhooks();
builder.Services.AddTerraScaleSecurity();
builder.Services.AddTerraScaleCors(config);
builder.Services.AddTerraScaleReplication(config);
builder.Services.AddTerraScaleAnalytics();
builder.Services.AddTerraScaleRealtime();
builder.Services.AddTerraScaleLive();
builder.Services.AddTerraScaleAuthCleanup();
builder.Services.AddTerraScaleMail();
builder.Services.AddSingleton<AuthEmailService>();
builder.Services.AddTerraScaleEndpoints(options =>
{
    options.Title = "TerraScale";
    options.Version = "terrascale";
    options.ScalarRoute = "/api/docs";
});
builder.Services.AddTerraScaleDashboard(DashboardOptions.ForLoopback(
    config.Port,
    config.PublicUrl,
    config.Region,
    config.Node,
    config.Google.IsConfigured,
    config.GitHub.IsConfigured,
    config.Stripe.IsConfigured,
    security.MaxObjectBytes));
builder.Services.AddSingleton<IDashboardLiveSource, ServerDashboardLiveSource>();
builder.Services.AddSingleton<IOAuthConsentBridge, ServerOAuthConsentBridge>();

var app = builder.Build();

var startupLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("TerraScale.Startup");
foreach (var warning in ProductionConfigWarnings(productionConfig))
{
    StartupLog.OptionalIntegrationDisabled(startupLogger, warning);
}

var systemStore = app.Services.GetRequiredService<SystemStore>();
await systemStore.InitializeAsync(app.Lifetime.ApplicationStopping);

if (TeamStoreFailure(await app.Services.GetRequiredService<ProjectTeamStore>().InitializeAsync(app.Lifetime.ApplicationStopping)) is { } teamStoreFailure)
{
    throw new InvalidOperationException(teamStoreFailure);
}

if (AuditStoreFailure(await app.Services.GetRequiredService<AuditStore>().InitializeAsync(app.Lifetime.ApplicationStopping)) is { } auditStoreFailure)
{
    throw new InvalidOperationException(auditStoreFailure);
}

var authStoreOutcome = await app.Services.GetRequiredService<AuthStore>().InitializeAsync(app.Lifetime.ApplicationStopping);
if (InitializeFailure(authStoreOutcome) is { } authStoreFailure)
{
    throw new InvalidOperationException(authStoreFailure);
}

var mfaStoreOutcome = await app.Services.GetRequiredService<MfaStore>().InitializeAsync(app.Lifetime.ApplicationStopping);
if (InitializeFailure(mfaStoreOutcome) is { } mfaStoreFailure)
{
    throw new InvalidOperationException(mfaStoreFailure);
}

var oidcKeyOutcome = await app.Services.GetRequiredService<OidcKeyService>().InitializeAsync(app.Lifetime.ApplicationStopping);
if (InitializeFailure(oidcKeyOutcome) is { } oidcKeyFailure)
{
    throw new InvalidOperationException(oidcKeyFailure);
}

await app.Services.GetRequiredService<BillingStore>().InitializeAsync(app.Lifetime.ApplicationStopping);
await app.UseTerraScaleBackupsAsync(app.Lifetime.ApplicationStopping);
await app.UseTerraScaleTieringAsync(app.Lifetime.ApplicationStopping);
await app.UseTerraScaleWebhooksAsync(app.Lifetime.ApplicationStopping);
app.WireTerraScaleEngineTiering();
app.ReportTerraScaleMail();

app.UseTerraScaleTelemetry(config);
app.UseTerraScaleHttpHardening(config);
app.UseTerraScaleAnalytics();
app.UseTerraScaleSecurity();
app.UseTerraScaleRequestQuota();
app.UseTerraScaleReplication();
app.UseTerraScaleRealtime();
app.UseResponseCompression();
app.MapStaticAssets();
app.MapTerraScaleEndpoints();
app.MapTerraScaleOpenApi();

await app.RunAsync();

static string? ProductionConfigFailure(ProductionConfigOutcome outcome) => outcome switch
{
    ProductionConfigValid => null,
    ProductionConfigInvalid invalid => "Production configuration is incomplete:" + Environment.NewLine + "  - " + string.Join(Environment.NewLine + "  - ", invalid.Problems),
};

static IReadOnlyList<string> ProductionConfigWarnings(ProductionConfigOutcome outcome) => outcome switch
{
    ProductionConfigValid valid => valid.Warnings,
    ProductionConfigInvalid => [],
};

static void ListenInternal(KestrelServerOptions options, string bind, int port)
{
    if (string.Equals(bind, "localhost", StringComparison.OrdinalIgnoreCase))
    {
        options.ListenLocalhost(port);
        return;
    }

    var address = bind is "*" or "+" ? IPAddress.Any
        : IPAddress.TryParse(bind.Trim('[', ']'), out var parsed) ? parsed
        : throw new InvalidOperationException($"TS_INTERNAL_BIND '{bind}' must be an IP address, '*' or 'localhost'.");
    options.Listen(address, port);
}

static string? InitializeFailure(AuthInitializeOutcome outcome) => outcome switch
{
    AuthReady => null,
    AuthInitializeFailed failed => $"{failed.Component} failed to initialize: {failed.Reason}",
};

static string? TeamStoreFailure(TeamStoreInitOutcome outcome) => outcome switch
{
    TeamStoreReady => null,
    SystemStorageError failure => $"Project team store failed to initialize: {failure.Message}",
};

static string? AuditStoreFailure(AuditStoreInitOutcome outcome) => outcome switch
{
    AuditStoreReady => null,
    SystemStorageError failure => $"Audit store failed to initialize: {failure.Message}",
};
