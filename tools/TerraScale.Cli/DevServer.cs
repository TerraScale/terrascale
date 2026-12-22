using System.Diagnostics;
using Microsoft.AspNetCore.Connections;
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

        if (Directory.EnumerateFiles(directory, "*.csproj").Take(2).Count() != 1)
        {
            return Program.Error("The app directory must contain exactly one .csproj file.");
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
        await Program.WarnSdkAsync(directory, ct);
        var initial = await ReloadAsync(apps, key, directory, ct);
        if (initial == Reload.Failed && (!watch || !await AvailableAsync(apps, key, ct)))
        {
            return 1;
        }
        app.Use(async (context, next) =>
        {
            context.Response.Headers["X-Request-ID"] = context.TraceIdentifier;
            if (!IsAllowedHost(context.Request.Host, port))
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
        try
        {
            await app.StartAsync(ct);
        }
        catch (Exception error) when (error is AddressInUseException || error.InnerException is AddressInUseException)
        {
            return Program.Error($"Port {port} is already in use. Run ts dev --port <PORT>.");
        }
        Console.WriteLine($"{name}  {url}");
        if (watch)
        {
            Console.WriteLine("Watching for changes. Press Ctrl+C to stop.");
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, app.Lifetime.ApplicationStopping);
        var watcher = watch ? DevWatcher.WatchAsync(directory, initial == Reload.Stale, async token =>
        {
            var status = await ReloadAsync(apps, key, directory, token);
            if (status == Reload.Failed)
            {
                Console.Error.WriteLine("Serving the last good version.");
            }
            return status == Reload.Stale;
        }, stop.Token) : Task.CompletedTask;
        await app.WaitForShutdownAsync(ct);
        await watcher;
        return 0;
    }

    private static bool IsAllowedHost(HostString host, int port)
    {
        var name = host.Host;
        if (!string.Equals(name, "127.0.0.1", StringComparison.Ordinal)
            && !string.Equals(name, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return (host.Port ?? 80) == port;
    }

    private static async Task<bool> AvailableAsync(AppService apps, AppKey key, CancellationToken ct) =>
        await apps.GetAsync(key, ct) switch
        {
            Hosting.HostedAppInfo => true,
            HostingError => false,
        };

    private enum Reload
    {
        Failed,
        Ready,
        Stale,
    }

    private static async Task<Reload> ReloadAsync(AppService apps, AppKey key, string directory, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var built = await AppBuild.PublishAsync(directory, rebuild: false, sharedCompiler: true, ct);
        var compiled = Stopwatch.GetElapsedTime(started);
        return built switch
        {
            AppBuildOutput output => await ActivateAsync(output),
            HostingError error => Failed(error),
        };

        async Task<Reload> ActivateAsync(AppBuildOutput output)
        {
            var request = new Hosting.DeployAppRequest(new global::TerraScale.DeployAppRequest(output.Component).Compressed().Component, Database: "main");
            return await apps.DeployAsync(key, request, ct) switch
            {
                Hosting.HostedAppInfo app => await ReadyAsync(app, directory, output, compiled, Stopwatch.GetElapsedTime(started) - compiled, ct),
                HostingError error => Failed(error),
            };
        }
    }

    private static Reload Failed(HostingError error)
    {
        Console.Error.WriteLine(error.Message);
        return Reload.Failed;
    }

    private static async Task<Reload> ReadyAsync(Hosting.HostedAppInfo app, string directory, AppBuildOutput output, TimeSpan build, TimeSpan activate, CancellationToken ct)
    {
        var source = output.Cached ? "unchanged" : $"build {build.TotalSeconds:F1}s";
        Console.WriteLine($"Active {app.Version[..12]}   {source}   activate {activate.TotalMilliseconds:F0}ms");
        if (output.Stamp is not { } stamp)
        {
            Console.WriteLine("Files changed during the build. Rebuilding before the preview is updated.");
            return Reload.Stale;
        }

        try
        {
            await BuildStore.WriteAsync(BuildStore.PreviewDirectory(directory), output.Component, stamp, ct);
            Console.WriteLine("Run ts deploy --preview in this app directory to publish this build.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("Could not update bin/preview. Use ts deploy to rebuild before deployment.");
        }
        return Reload.Ready;
    }
}
