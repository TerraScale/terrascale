using System.Diagnostics;
using TerraScale.Endpoints.Razor;
using TerraScale.Engine;
using TerraScale.Hosting;
using TerraScale.Ui.Runtime;

namespace TerraScale.Cli;

internal static class DevServer
{
    public static async Task<int> RunAsync(string directory, string name, int port, bool watch, CancellationToken ct)
    {
        if (!Directory.Exists(directory))
        {
            return Program.Error("App folder not found. Create a project with ts new my-app.");
        }

        var address = $"127.0.0.1:{port}";
        var url = "http://" + address;
        var key = new AppKey("00000000000000000000000001", name);
        var data = Directory.CreateDirectory(Path.Combine(directory, ".terrascale-data"));
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection();
        builder.WebHost.UseStaticWebAssets().UseUrls(url);
        builder.WebHost.ConfigureKestrel(static options => options.Limits.MaxRequestBodySize = HostingLimits.MaxRequestBytes);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddRazorComponents();
        builder.Services.AddScoped<RazorFragmentRenderer>();
        builder.Services.AddSingleton<DashboardAssets>();
        builder.Services.AddSingleton(sp => new DocumentEngine(data.FullName, sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton(new LocalAppFiles(Path.Combine(data.FullName, "files")).Bind());
        builder.Services.AddSingleton(AppMerchantDirectory.Local);
        builder.Services.AddApplicationHosting(new HostingDatabase("apps", false), new AppOrigins("localhost", port));
        await using var app = builder.Build();
        var schema = app.Services.GetRequiredService<HostingSchema>();
        var setup = await schema.InitializeAsync(ct);
        var initialized = setup switch
        {
            HostingSuccess => 0,
            HostingError error => Program.Error(error.Message),
        };
        if (initialized != 0)
        {
            return initialized;
        }

        var apps = app.Services.GetRequiredService<AppService>();
        var web = app.Services.GetRequiredService<AppWeb>();
        var assets = app.Services.GetRequiredService<DashboardAssets>();
        var initial = await ReloadAsync(apps, key, directory, ct);
        if (!initial && (!watch || !await AvailableAsync(apps, key, ct)))
        {
            return 1;
        }
        app.Use(async (context, next) =>
        {
            context.Response.Headers["X-Request-ID"] = context.TraceIdentifier;
            if (context.Request.Host.Value != address && context.Request.Host.Value != $"localhost:{port}")
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
            }
            else if (AppWeb.IsAsset(context.Request, assets))
            {
                await next(context);
            }
            else
            {
                await web.HandleAsync(context, key);
            }
        });
        app.MapStaticAssets();
        await app.StartAsync(ct);
        Console.WriteLine($"{name}  {url}");
        if (watch)
        {
            Console.WriteLine("Watching for changes. Press Ctrl+C to stop.");
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, app.Lifetime.ApplicationStopping);
        var watcher = watch ? DevWatcher.WatchAsync(directory, async token =>
        {
            if (!await ReloadAsync(apps, key, directory, token))
            {
                Console.Error.WriteLine("Serving the last good version.");
            }
        }, stop.Token) : Task.CompletedTask;
        await app.WaitForShutdownAsync(ct);
        await watcher;
        return 0;
    }

    private static async Task<bool> AvailableAsync(AppService apps, AppKey key, CancellationToken ct) =>
        await apps.GetAsync(key, ct) switch
        {
            HostedAppInfo => true,
            HostingError => false,
        };

    private static async Task<bool> ReloadAsync(AppService apps, AppKey key, string directory, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var built = await AppBuild.PublishAsync(directory, ct);
        var compiled = Stopwatch.GetElapsedTime(started);
        return built switch
        {
            byte[] bytes => await ActivateAsync(bytes),
            HostingError error => Failed(error),
        };

        async Task<bool> ActivateAsync(byte[] bytes)
        {
            var request = new DeployAppRequest(new Sdk.DeployAppRequest(bytes).Compressed().Component, Database: "main");
            return await apps.DeployAsync(key, request, ct) switch
            {
                HostedAppInfo app => await ReadyAsync(app, directory, bytes, compiled, Stopwatch.GetElapsedTime(started) - compiled, ct),
                HostingError error => Failed(error),
            };
        }
    }

    private static bool Failed(HostingError error)
    {
        Console.Error.WriteLine(error.Message);
        return false;
    }

    private static async Task<bool> ReadyAsync(HostedAppInfo app, string directory, byte[] bytes, TimeSpan build, TimeSpan activate, CancellationToken ct)
    {
        Console.WriteLine($"Active {app.Version[..12]}   build {build.TotalSeconds:F1}s   activate {activate.TotalMilliseconds:F0}ms");
        try
        {
            await AppBuild.SaveAsync(AppBuild.PreviewPath(directory), bytes, ct);
            Console.WriteLine("Run ts deploy --preview in this app directory to publish this build.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("Could not update bin/preview/app.wasm. Use ts deploy to rebuild before deployment.");
        }
        return true;
    }
}
