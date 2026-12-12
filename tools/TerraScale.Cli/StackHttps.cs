using System.Net;
using Yarp.ReverseProxy.Forwarder;

namespace TerraScale.Cli;

internal static class StackHttps
{
    private const string Suffix = ".dev.localhost";

    internal static bool Allowed(string hostname)
    {
        if (hostname.Equals("localhost", StringComparison.OrdinalIgnoreCase) || hostname == "127.0.0.1")
        {
            return true;
        }
        return hostname.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase)
            && TerraScale.Hosting.StackRules.ValidName(hostname[..^Suffix.Length].ToLowerInvariant());
    }

    public static async Task<int> RunAsync(Uri address, Uri backend, string project, CancellationToken ct)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrelHttpsConfiguration().ConfigureKestrel(options =>
            options.ListenLocalhost(address.Port, listener => listener.UseHttps()));
        builder.Services.AddHttpForwarder();
        await using var app = builder.Build();
        using var invoker = new HttpMessageInvoker(new SocketsHttpHandler
        {
            UseProxy = false,
            UseCookies = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(5),
        });
        var forwarder = app.Services.GetRequiredService<IHttpForwarder>();
        var config = new ForwarderRequestConfig { ActivityTimeout = TimeSpan.FromMinutes(5), AllowResponseBuffering = false };
        app.UseWebSockets();
        app.Run(async context =>
        {
            var host = context.Request.Host;
            if (!Allowed(host.Host) || (host.Port ?? 443) != address.Port)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            var headers = context.Request.Headers;
            headers.Remove("Forwarded");
            headers.Remove("X-Forwarded-Prefix");
            headers["X-Forwarded-Host"] = host.Value;
            headers["X-Forwarded-Proto"] = "https";
            headers["X-Forwarded-For"] = context.Connection.RemoteIpAddress?.ToString();
            await forwarder.SendAsync(context, backend.AbsoluteUri, invoker, config, HttpTransformer.Empty);
        });

        try
        {
            await app.StartAsync(ct);
        }
        catch (InvalidOperationException)
        {
            return Program.Error("Could not start HTTPS. Check the local certificate with dotnet dev-certs https --check and verify the port is free.");
        }
        Console.WriteLine($"Ready at {address}  ·  {project}");
        Console.WriteLine("Press Ctrl+C to stop. Named volumes persist.");
        await app.WaitForShutdownAsync(ct);
        return ct.IsCancellationRequested ? 130 : 0;
    }
}
