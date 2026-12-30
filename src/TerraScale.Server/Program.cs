using Microsoft.AspNetCore.DataProtection;
using TerraScale.Server.Features.Consistency;
using TerraScale.Server.Features.UserPools;
using NATS.Client.Core;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Features.Mcp;
using TerraScale.Server.Features.Hosting;
using TerraScale.Server.Features.Local;
using TerraScale.Endpoints;
using TerraScale.Functions.Hosting;
using TerraScale.Endpoints.Razor;
using TerraScale.Server;
using TerraScale.Server.Features.Functions;
using TerraScale.Server.Features.Functions.Api;
using TerraScale.Server.Features.Projects;
using TerraScale.Server.Features.Projects.Transfers;
using TerraScale.Server.Infrastructure;
using TerraScale.Ui.Components;
using TerraScale.Ui.Runtime;

if (args is ["build-id"])
{
    Console.WriteLine(TerraScale.Functions.Protocol.BuildIdentity.Current);
    return;
}

if (args is ["platform-migration" or "platform-maintenance", .. var command])
{
    Environment.ExitCode = await PlatformOperator.ExecuteAsync(command);
    return;
}

LocalServerOptions? local = null;
if (args is [LocalServerOptions.Command, .. var localArgs])
{
    var parsed = LocalServerOptions.Parse(localArgs);
    var (options, message, exitCode) = parsed switch
    {
        LocalServerOptions valid => (valid, string.Empty, 0),
        LocalServerHelp => ((LocalServerOptions?)null, LocalServerOptions.Usage, 0),
        LocalServerInvalid invalid => ((LocalServerOptions?)null, $"{invalid.Message}\n\n{LocalServerOptions.Usage}", 2),
    };
    if (options is null)
    {
        await (exitCode == 0 ? Console.Out : Console.Error).WriteLineAsync(message);
        Environment.ExitCode = exitCode;
        return;
    }

    options.ApplyEnvironment();
    local = options;
    args = [];
}

using var localData = local;
var config = ServerConfig.FromEnvironment() with { LocalServer = local };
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
builder.Services.AddTerraScaleStrongConsistency();
builder.Services.AddTerraScaleUserPools();
builder.Services.AddTerraScaleChannels();

builder.Services
    .AddTerraScaleCore(config, security, productionConfig)
    .AddTerraScaleQueues()
    .AddSingleton<StalledWorkWatchdog>()
    .AddHostedService(static sp => sp.GetRequiredService<StalledWorkWatchdog>())
    .AddTerraScaleHttp(config)
    .AddTerraScaleMcp()
    .AddTerraScaleProjects()
    .AddTerraScaleTransfers()
    .AddTerraScaleAuth(config)
    .AddTerraScaleBilling()
    .AddHostedApps(config)
    .AddTerraScaleObjectStorage()
    .AddTerraScalePlatformEvents()
    .AddTerraScaleBackups()
    .AddTerraScaleTiering()
    .AddTerraScaleWebhooks()
    .AddTerraScaleSecurity()
    .AddTerraScaleAnalytics()
    .AddEndpointNames()
    .AddTerraScaleRealtime()
    .AddTerraScaleLive()
    .AddTerraScaleMail()
    .AddTerraScaleServerDashboard(config, security)
    .AddTerraScaleFunctions(FunctionsSettings.FromEnvironment(config.DataDirectory, [config.Port, config.InternalPort ?? 0], [config.UnixSocket, config.UnixH2Socket], config.IsProduction))
    .AddTerraScaleFunctionsApi(config);

builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
foreach (var keyFileWriter in builder.Services
    .Where(static service => service.ServiceType == typeof(IHostedService) && service.ImplementationType?.Assembly == typeof(IDataProtectionBuilder).Assembly)
    .ToArray())
{
    builder.Services.Remove(keyFileWriter);
}

var app = builder.Build();

app.MapTerraScaleMcp();
app.UseTerraScalePipeline(config);
app.MapStaticAssets();
app.MapTerraScaleEndpoints();
app.MapFunctionsHttp();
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
        return RazorResults.Page<NotFoundPage>(
            DashboardResponses.Parameters((nameof(NotFoundPage.SignedIn), DashboardCookies.Read(context, DashboardCookies.Session) is not null)),
            StatusCodes.Status404NotFound);
    }

    return RequestAuth.UnknownRouteResult();
}).ExcludeFromDescription();
app.RequireEndpointNames();

await app.RunAsync();
