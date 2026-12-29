using System.Net;
using System.Net.Sockets;

namespace TerraScale.Server.Features.Replication;

internal static class InternalPeerHttpFactory
{
    public const int DefaultMaxConnectionsPerServer = 64;

    public static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromMinutes(30);

    private const int KeepAliveTimeSeconds = 30;
    private const int KeepAliveIntervalSeconds = 10;
    private const int KeepAliveRetryCount = 5;

    public static SocketsHttpHandler CreateHandler(
        TimeSpan? connectTimeout = null,
        int maxConnectionsPerServer = DefaultMaxConnectionsPerServer,
        bool useCookies = false) =>
        new()
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = useCookies,
            PooledConnectionLifetime = Timeout.InfiniteTimeSpan,
            PooledConnectionIdleTimeout = DefaultIdleTimeout,
            MaxConnectionsPerServer = maxConnectionsPerServer,
            Expect100ContinueTimeout = TimeSpan.Zero,
            ConnectTimeout = connectTimeout ?? DefaultConnectTimeout,
            ConnectCallback = ConnectAsync,
        };

    public static HttpClient CreateClient(
        TimeSpan? connectTimeout = null,
        int maxConnectionsPerServer = DefaultMaxConnectionsPerServer,
        bool useCookies = false) =>
        new(CreateHandler(connectTimeout, maxConnectionsPerServer, useCookies), disposeHandler: true)
        {
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            Timeout = Timeout.InfiniteTimeSpan,
        };

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var endPoint = context.DnsEndPoint;
        if (IPAddress.TryParse(endPoint.Host, out var ip))
        {
            return await ConnectAddressAsync(ip, endPoint.Port, cancellationToken);
        }

        var addresses = await Dns.GetHostAddressesAsync(endPoint.Host, cancellationToken);
        if (addresses.Length == 0)
        {
            throw new SocketException((int)SocketError.HostNotFound);
        }

        SocketException? lastError = null;
        for (var i = 0; i < addresses.Length; i++)
        {
            try
            {
                return await ConnectAddressAsync(addresses[i], endPoint.Port, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (SocketException ex)
            {
                lastError = ex;
            }
        }

        throw lastError ?? new SocketException((int)SocketError.HostNotFound);
    }

    private static async ValueTask<Stream> ConnectAddressAsync(IPAddress address, int port, CancellationToken cancellationToken)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            ConfigureSocket(socket);
            await socket.ConnectAsync(address, port, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static void ConfigureSocket(Socket socket)
    {
        socket.NoDelay = true;
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, KeepAliveTimeSeconds);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, KeepAliveIntervalSeconds);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, KeepAliveRetryCount);
        }
        catch (Exception ex) when (ex is SocketException or PlatformNotSupportedException)
        {
        }
    }
}
