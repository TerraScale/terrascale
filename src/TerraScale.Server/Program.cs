using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Logging;
using TerraScale.Server;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

var config = ServerConfig.FromEnvironment();

var builder = WebApplication.CreateSlimBuilder(args);
builder.Logging.AddTerraScaleLogging("terrascale");
builder.WebHost.UseUrls($"http://0.0.0.0:{config.Port}");

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, ServerJsonContext.Default);
    options.SerializerOptions.TypeInfoResolverChain.Insert(1, EngineJsonContext.Default);
});

builder.Services.AddSingleton(config);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(sp => new DocumentEngine(config.DataDirectory, sp.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton<CryptoService>();
builder.Services.AddSingleton<SystemStore>();
builder.Services.AddSingleton<FileBlobStore>();
builder.Services.AddSingleton<RequestAuth>();
builder.Services.AddSingleton<DatabaseAccess>();

builder.Services.AddTerraScaleEndpoints();
builder.Services.AddOpenApi();

var app = builder.Build();

var systemStore = app.Services.GetRequiredService<SystemStore>();
await systemStore.InitializeAsync(app.Lifetime.ApplicationStopping);

app.MapTerraScaleEndpoints();
app.MapTerraScaleOpenApi("/docs");

await app.RunAsync();
