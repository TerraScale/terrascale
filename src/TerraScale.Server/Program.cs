using NATS.Client.Core;
using TerraScale.Server.Features.ContainerDeployments;
using TerraScale.Server.Features.Containers;
using TerraScale.Server.Features.Hosting;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Razor;
using TerraScale.Server;
using TerraScale.Server.Features.Projects;
using TerraScale.Server.Infrastructure;
using TerraScale.Ui.Components;

if (args is ["platform-maintenance"])
{
    await PlatformOperator.ServeMaintenanceAsync();
    return;
}

if (args is ["platform-migration", .. var command])
{
    Environment.ExitCode = await PlatformOperator.ExecuteAsync(command);
    return;
}

var config = ServerConfig.FromEnvironment();
var security = SecurityConfig.FromEnvironment();
var trustedProxies = TrustedProxies.FromEnvironment();
var productionConfig = ProductionConfigValidator.ValidateOrThrow(config, trustedProxies.TrustAll);

var layoutLease = PlatformMigrationLease.Acquire(config.DataDirectory, exclusive: false);
var (lease, failure) = layoutLease switch
{
    FileStream held => (held, (string?)null),
    PlatformLeaseUnavailable unavailable => ((FileStream?)null, unavailable.Detail),
};
if (lease is null)
{
    await Console.Error.WriteLineAsync(failure);
    Environment.ExitCode = 1;
    return;
}

await using var platformLease = lease;
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});

builder.AddTerraScaleHost(config, security);
builder.AddTerraScaleTelemetry(config, trustedProxies);

if (ServerConfig.ReadSecret(["TS_NATS_URL"], ["TS_NATS_URL_FILE"]) is { Length: > 0 } broker)
{
    var options = RegionalBrokers.Configure(broker, config.Region);
    builder.Services.AddSingleton<INatsConnection>(_ => new NatsConnection(options));
}
builder.Services.AddTerraScaleQueues();
builder.Services.AddTerraScaleChannels();

builder.Services
    .AddTerraScaleCore(config, security, productionConfig)
    .AddTerraScaleHttp(config)
    .AddTerraScaleProjects()
    .AddTerraScaleAuth(config)
    .AddTerraScaleBilling()
    .AddHostedApps(config)
    .AddContainerDeployments()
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
    .AddTerraScaleContainerUsage()
    .AddTerraScaleMail()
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
