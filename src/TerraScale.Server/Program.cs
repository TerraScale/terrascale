using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Features;
using System.Text.Json.Serialization.Metadata;
using TerraScale.Dashboard;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Backups;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Features.Webhooks;
using TerraScale.Server.Infrastructure;
using TerraScale.Server.Infrastructure.ObjectStorage;

var config = ServerConfig.FromEnvironment();
var security = SecurityConfig.FromEnvironment();

var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});
builder.WebHost.UseStaticWebAssets();
builder.AddTerraScaleTelemetry(config);
builder.WebHost.UseUrls($"http://0.0.0.0:{config.Port}");

builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = DashboardOptions.RequestBodyLimit(security.MaxObjectBytes));
builder.Services.Configure<FormOptions>(options => options.MultipartBodyLengthLimit = DashboardOptions.MultipartBodyLimit(security.MaxObjectBytes));

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.TypeInfoResolver = new DefaultJsonTypeInfoResolver();
    options.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
});

builder.Services.AddSingleton(config);
builder.Services.AddSingleton(security);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(sp => new DocumentEngine(config.DataDirectory, sp.GetRequiredService<TimeProvider>(), config.Node));
builder.Services.AddSingleton<CryptoService>();
builder.Services.AddSingleton<SystemStore>();
builder.Services.AddSingleton<FileBlobStore>();
builder.Services.AddSingleton<RequestAuth>();
builder.Services.AddSingleton<DatabaseAccess>();
builder.Services.AddSingleton<AuthStore>();
builder.Services.AddSingleton<OidcKeyService>();
builder.Services.AddSingleton<SocialAuthAdapter>();
builder.Services.AddSingleton<BillingStore>();
builder.Services.AddSingleton<StripeAdapter>();

builder.Services.AddHttpClient();
builder.Services.AddTerraScaleObjectStorage();
builder.Services.AddTerraScalePlatformEvents();
builder.Services.AddTerraScaleBackups();
builder.Services.AddTerraScaleTiering();
builder.Services.AddTerraScaleWebhooks();
builder.Services.AddTerraScaleSecurity();
builder.Services.AddTerraScaleReplication(config);
builder.Services.AddTerraScaleAnalytics();
builder.Services.AddTerraScaleRealtime();
builder.Services.AddTerraScaleAuthCleanup();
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

var systemStore = app.Services.GetRequiredService<SystemStore>();
await systemStore.InitializeAsync(app.Lifetime.ApplicationStopping);

var authStoreOutcome = await app.Services.GetRequiredService<AuthStore>().InitializeAsync(app.Lifetime.ApplicationStopping);
if (InitializeFailure(authStoreOutcome) is { } authStoreFailure)
{
    throw new InvalidOperationException(authStoreFailure);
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

app.UseTerraScaleTelemetry(config);
app.UseTerraScaleAnalytics();
app.UseTerraScaleSecurity();
app.UseTerraScaleRequestQuota();
app.UseTerraScaleReplication();
app.UseTerraScaleRealtime();
app.MapStaticAssets();
app.MapTerraScaleEndpoints();
app.MapTerraScaleOpenApi();

await app.RunAsync();

static string? InitializeFailure(AuthInitializeOutcome outcome) => outcome switch
{
    AuthReady => null,
    AuthInitializeFailed failed => $"{failed.Component} failed to initialize: {failed.Reason}",
};
