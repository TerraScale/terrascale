using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Logging;
using TerraScale.Server;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

var config = ServerConfig.FromEnvironment();

var builder = WebApplication.CreateSlimBuilder(args);
builder.Logging.AddTerraScaleLogging("terrascale");
builder.WebHost.UseUrls($"http://0.0.0.0:{config.Port}");

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, ServerJsonContext.Default);
    options.SerializerOptions.TypeInfoResolverChain.Insert(1, EngineJsonContext.Default);
    options.SerializerOptions.TypeInfoResolverChain.Insert(2, AuthJsonContext.Default);
    options.SerializerOptions.TypeInfoResolverChain.Insert(3, BillingJsonContext.Default);
});

builder.Services.AddSingleton(config);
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
builder.Services.AddTerraScaleReplication(config);
builder.Services.AddTerraScaleEndpoints(options =>
{
    options.Title = "TerraScale";
    options.Version = "terrascale";
    options.ScalarRoute = "/api/docs";
});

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

app.UseTerraScaleReplication();
app.MapTerraScaleEndpoints();
app.MapTerraScaleOpenApi();

await app.RunAsync();

static string? InitializeFailure(AuthInitializeOutcome outcome) => outcome switch
{
    AuthReady => null,
    AuthInitializeFailed failed => $"{failed.Component} failed to initialize: {failed.Reason}",
};
