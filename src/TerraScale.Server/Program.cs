using TerraScale.Endpoints;
using TerraScale.Server;
using TerraScale.Server.Features.Projects;
using TerraScale.Server.Infrastructure;

var config = ServerConfig.FromEnvironment();
var security = SecurityConfig.FromEnvironment();
var trustedProxies = TrustedProxies.FromEnvironment();
var productionConfig = ProductionConfigValidator.ValidateOrThrow(config, trustedProxies.TrustAll);

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});

builder.AddTerraScaleHost(config, security);
builder.AddTerraScaleTelemetry(config, trustedProxies);

builder.Services
    .AddTerraScaleCore(config, security, productionConfig)
    .AddTerraScaleHttp(config)
    .AddTerraScaleProjects()
    .AddTerraScaleAuth()
    .AddTerraScaleBilling()
    .AddTerraScaleObjectStorage()
    .AddTerraScalePlatformEvents()
    .AddTerraScaleBackups()
    .AddTerraScaleTiering()
    .AddTerraScaleWebhooks()
    .AddTerraScaleSecurity()
    .AddTerraScaleReplication(config)
    .AddTerraScaleAnalytics()
    .AddTerraScaleRealtime()
    .AddTerraScaleLive()
    .AddTerraScaleMail()
    .AddTerraScaleServerDashboard(config, security);

var app = builder.Build();

app.UseTerraScalePipeline(config);
app.MapStaticAssets();
app.MapTerraScaleEndpoints();
app.RequireProjectAccessRows();
app.MapTerraScaleOpenApi();

await app.RunAsync();
