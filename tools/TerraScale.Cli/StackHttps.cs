using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Connections;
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

    internal static string? CheckPort(int port)
    {
        if (TryBind(IPAddress.Loopback, port) is { } ipv4Error)
        {
            return ipv4Error;
        }
        if (Socket.OSSupportsIPv6 && TryBind(IPAddress.IPv6Loopback, port, ignoreUnavailable: true) is { } ipv6Error)
        {
            return ipv6Error;
        }
        return null;
    }

    private static string? TryBind(IPAddress address, int port, bool ignoreUnavailable = false)
    {
        try
        {
            using var listener = new TcpListener(address, port);
            listener.Start();
            listener.Stop();
            return null;
        }
        catch (SocketException error) when (ignoreUnavailable && error.SocketErrorCode is SocketError.AddressNotAvailable
            or SocketError.AddressFamilyNotSupported or SocketError.ProtocolNotSupported)
        {
            return null;
        }
        catch (Exception error) when (error is SocketException or IOException or UnauthorizedAccessException)
        {
            return PortError(port, error);
        }
    }

    private static string PortError(int port, Exception error)
    {
        var socket = error as SocketException ?? error.InnerException as SocketException;
        if (error is AddressInUseException || socket?.SocketErrorCode == SocketError.AddressAlreadyInUse)
        {
            return $"Port {port} is already in use. Choose another port with --port PORT.";
        }
        if (error is UnauthorizedAccessException || socket?.SocketErrorCode == SocketError.AccessDenied)
        {
            return $"Permission denied binding port {port}. Choose an unprivileged port such as --port 5080.";
        }
        if (error is InvalidOperationException)
        {
            return "Could not start HTTPS. Check the local certificate with dotnet dev-certs https --check and verify the port is free.";
        }
        return $"Could not bind local port {port}. Choose another port with --port PORT.";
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
        catch (Exception error) when (error is InvalidOperationException or IOException or SocketException or UnauthorizedAccessException)
        {
            return Program.Error(PortError(address.Port, error));
        }
        Console.WriteLine($"Ready at {address}  ·  {project}");
        Console.WriteLine("Press Ctrl+C to stop. Named volumes persist.");
        await app.WaitForShutdownAsync(ct);
        return ct.IsCancellationRequested ? 130 : 0;
    }
}
