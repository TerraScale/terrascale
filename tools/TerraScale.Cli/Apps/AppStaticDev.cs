using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using TerraScale.Cli.Toolchains;

namespace TerraScale.Cli.Apps;

internal static partial class AppStatic
{
    private sealed record Snapshot(string Revision, Dictionary<string, LocalAppAsset> Files);

    internal static async Task<int> DevAsync(DetectedApp site, string? name, int port, bool watch, CancellationToken ct)
    {
        var request = new AppDeployRequest(site.Directory, name, null, null, false, false, false, true, Development: true);
        async Task<Snapshot?> ReloadAsync()
        {
            var result = await BuildAsync(site, request, ct);
            if (result is AppDeployFailure error)
            {
                Console.WriteLine($"{error.Code}  {error.Message}");
                return null;
            }
            return result switch
            {
                AppDeployBuild build => new Snapshot(Guid.NewGuid().ToString("N"), build.StaticAssets!.ToDictionary(a => "/" + a.Entry.Path, StringComparer.Ordinal)),
                AppDeployFailure => throw new InvalidOperationException(),
            };
        }

        var current = await ReloadAsync();
        if (current is null)
        {
            return AppExitCodes.Error;
        }
        var url = $"http://127.0.0.1:{port}";
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel().UseUrls(url);
        await using var server = builder.Build();
        server.Run(async context =>
        {
            var snapshot = Volatile.Read(ref current);
            var path = context.Request.Path.Value ?? "/";
            context.Response.Headers.CacheControl = "no-store";
            if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
            {
                context.Response.StatusCode = 405;
                return;
            }
            if (watch && path == "/.terrascale-revision")
            {
                await context.Response.WriteAsync(snapshot.Revision, context.RequestAborted);
                return;
            }
            if (path.EndsWith('/'))
            {
                path += "index.html";
            }
            if (!snapshot.Files.TryGetValue(path, out var file))
            {
                if (snapshot.Files.TryGetValue("/404.html", out file))
                {
                    context.Response.StatusCode = 404;
                }
                else
                {
                    file = snapshot.Files["/index.html"];
                }
            }
            if (!File.Exists(file.FullPath) || Skip(new FileInfo(file.FullPath)))
            {
                context.Response.StatusCode = 404;
                return;
            }
            var bytes = await File.ReadAllBytesAsync(file.FullPath, context.RequestAborted);
            if (Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)) != file.Entry.Sha256)
            {
                context.Response.StatusCode = 503;
                return;
            }
            context.Response.ContentType = file.Entry.ContentType;
            await context.Response.Body.WriteAsync(bytes, context.RequestAborted);
            if (watch && file.Entry.ContentType.StartsWith("text/html", StringComparison.Ordinal))
            {
                await context.Response.WriteAsync($$$"""
                    <script>setInterval(async()=>{try{if(await(await fetch('/.terrascale-revision')).text()!=='{{{snapshot.Revision}}}')location.reload()}catch{}},700)</script>
                    """, Encoding.UTF8, context.RequestAborted);
            }
        });
        await server.StartAsync(ct);
        Console.WriteLine($"live  {url}");
        try
        {
            if (!watch)
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            using var watcher = new FileSystemWatcher(site.Directory) { IncludeSubdirectories = true };
            var changes = System.Threading.Channels.Channel.CreateBounded<bool>(1);
            void Changed(object sender, FileSystemEventArgs args)
            {
                var parts = Path.GetRelativePath(site.Directory, args.FullPath).Split(Path.DirectorySeparatorChar);
                if (!parts.Any(p => p.StartsWith('.') || p == "node_modules") &&
                    !(site.BuildCommand.Length > 0 && parts[0] is "dist" or "out" or "build" or "public"))
                {
                    changes.Writer.TryWrite(true);
                }
            }
            watcher.Created += Changed;
            watcher.Deleted += Changed;
            watcher.Changed += Changed;
            watcher.Renamed += Changed;
            watcher.EnableRaisingEvents = true;
            while (await changes.Reader.WaitToReadAsync(ct))
            {
                await Task.Delay(120, ct);
                changes.Reader.TryRead(out _);
                if (await ReloadAsync() is { } next)
                {
                    Volatile.Write(ref current, next);
                    Console.WriteLine($"live  {url}");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            await server.StopAsync(CancellationToken.None);
        }
        return AppExitCodes.Ok;
    }
}
