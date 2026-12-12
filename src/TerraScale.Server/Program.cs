using TerraScale.Server.Features.Hosting;
using TerraScale.Server.Features.Stacks;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Razor;
using TerraScale.Server;
using TerraScale.Server.Features.Projects;
using TerraScale.Server.Infrastructure;
using TerraScale.Ui.Components;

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
    .AddSingleton<StackBridge>()
    .AddScoped<StackOperations>()
    .AddHostedApps(config)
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
    .AddTerraScaleQueues()
    .AddTerraScaleServerDashboard(config, security);

var app = builder.Build();

app.UseTerraScalePipeline(config);
app.MapStaticAssets();
app.MapTerraScaleEndpoints();
app.RequireProjectAccessRows();
app.MapTerraScaleOpenApi();
app.MapFallback(static (HttpContext context) =>
{
    var headers = context.Response.Headers;
    headers.XFrameOptions = "DENY";
    headers.ContentSecurityPolicy = "frame-ancestors 'none'";
    headers.CacheControl = "no-store";
    var accept = context.Request.Headers.Accept.ToString();
    if (accept.Contains("text/html", StringComparison.OrdinalIgnoreCase))
    {
        return RazorResults.Page<NotFoundPage>(statusCode: StatusCodes.Status404NotFound);
    }

    return RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "not_found", "The requested resource was not found.");
}).ExcludeFromDescription();

await app.RunAsync();
