using System.Net;
using System.Net.Sockets;
using TerraScale.Server.Features.Functions;
using TerraScale.Server.Features.Functions.Egress;
using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Webhooks;

public sealed class WebhookSsrfGuard(WebhookConfig config, PeerDiscovery? discovery = null, ReplicationConfig? replication = null)
{
    public const int MaxUrlLength = 2048;

    public const string BlockedPrefix = "Blocked by webhook SSRF guard";

    public async ValueTask<SsrfCheckOutcome> ValidateUrlAsync(string? url, CancellationToken cancellationToken)
    {
        var parsed = ParseUrl(url);
        return parsed switch
        {
            SsrfBlocked blocked => blocked,
            SsrfAllowed allowed => await ValidateHostAsync(allowed.Uri, cancellationToken),
        };
    }

    public SsrfCheckOutcome ParseUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return new SsrfBlocked("Webhook URL is required.");
        }

        var trimmed = url.Trim();
        if (trimmed.Length > MaxUrlLength)
        {
            return new SsrfBlocked($"Webhook URL must be at most {MaxUrlLength} characters.");
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return new SsrfBlocked("Webhook URL must be an absolute URL.");
        }

        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
        {
            return new SsrfBlocked("Webhook URL must use https.");
        }

        if (uri.UserInfo.Length > 0)
        {
            return new SsrfBlocked("Webhook URL must not contain credentials.");
        }

        if (uri.HostNameType is UriHostNameType.Unknown or UriHostNameType.Basic || uri.IdnHost.Length == 0)
        {
            return new SsrfBlocked("Webhook URL host is invalid.");
        }

        if (uri.Port is < 1 or > 65535)
        {
            return new SsrfBlocked("Webhook URL port is invalid.");
        }

        if (uri.Fragment.Length > 0)
        {
            return new SsrfBlocked("Webhook URL must not contain a fragment.");
        }

        if (uri.Scheme == Uri.UriSchemeHttp && !(config.AllowLoopback && IsLoopbackHost(uri)))
        {
            return new SsrfBlocked("Webhook URL must use https.");
        }

        return new SsrfAllowed(uri);
    }

    public async ValueTask<SsrfResolveOutcome> ResolveAsync(string host, CancellationToken cancellationToken)
    {
        var bare = StripBrackets(host);
        if (IPAddress.TryParse(bare, out var literal))
        {
            return Check([literal]);
        }

        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(bare, cancellationToken);
        }
        catch (SocketException ex)
        {
            return new SsrfBlocked($"Webhook host '{bare}' could not be resolved: {ex.SocketErrorCode}.");
        }
        catch (ArgumentException)
        {
            return new SsrfBlocked($"Webhook host '{bare}' is invalid.");
        }

        return addresses.Length == 0
            ? new SsrfBlocked($"Webhook host '{bare}' did not resolve to any address.")
            : Check(addresses);
    }

    public SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None,
        PooledConnectionLifetime = TimeSpan.FromMinutes(1),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
        ConnectTimeout = config.Timeout,
        ConnectCallback = ConnectAsync,
    };

    public static bool IsPublicAddress(IPAddress address, bool allowLoopback)
    {
        ArgumentNullException.ThrowIfNull(address);
        var ip = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            return IsPublicV4(ip.GetAddressBytes(), allowLoopback);
        }

        return ip.AddressFamily == AddressFamily.InterNetworkV6 && IsPublicV6(ip, allowLoopback);
    }

    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var resolved = await ResolveAsync(context.DnsEndPoint.Host, cancellationToken);
        var addresses = resolved switch
        {
            SsrfResolved ok => ok.Addresses,
            SsrfBlocked blocked => throw new HttpRequestException(HttpRequestError.ConnectionError, $"{BlockedPrefix}: {blocked.Reason}"),
        };

        SocketException? last = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException ex)
            {
                socket.Dispose();
                last = ex;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw new HttpRequestException(HttpRequestError.ConnectionError, $"Could not connect to webhook host '{context.DnsEndPoint.Host}'.", last);
    }

    private async ValueTask<SsrfCheckOutcome> ValidateHostAsync(Uri uri, CancellationToken cancellationToken)
    {
        var resolved = await ResolveAsync(uri.IdnHost, cancellationToken);
        return resolved switch
        {
            SsrfResolved => new SsrfAllowed(uri),
            SsrfBlocked blocked => blocked,
        };
    }

    private SsrfResolveOutcome Check(IPAddress[] addresses)
    {
        var denied = discovery is null ? [] : FunctionsApiRegistration.PeerNetworks(discovery, replication?.PublicUrl);
        var unwrapped = new IPAddress[addresses.Length];
        for (var i = 0; i < addresses.Length; i++)
        {
            var ip = addresses[i].IsIPv4MappedToIPv6 ? addresses[i].MapToIPv4() : addresses[i];
            if (!IsPublicAddress(ip, config.AllowLoopback)
                || (!(config.AllowLoopback && IPAddress.IsLoopback(ip))
                    && denied.Exists(network => EgressAddresses.InNetwork(ip, network.Network, network.Prefix))))
            {
                return new SsrfBlocked("Webhook destination is not allowed.");
            }

            unwrapped[i] = ip;
        }

        return new SsrfResolved(unwrapped);
    }

    private static bool IsLoopbackHost(Uri uri)
    {
        var host = StripBrackets(uri.IdnHost);
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(host, out var ip)
            && IPAddress.IsLoopback(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip);
    }

    private static string StripBrackets(string host) =>
        host.Length > 1 && host[0] == '[' && host[^1] == ']' ? host[1..^1] : host;

    private static bool IsPublicV4(byte[] b, bool allowLoopback)
    {
        if (b[0] == 127)
        {
            return allowLoopback;
        }

        return !(b[0] == 0
            || b[0] == 10
            || (b[0] == 100 && (b[1] & 0xC0) == 64)
            || (b[0] == 169 && b[1] == 254)
            || (b[0] == 172 && (b[1] & 0xF0) == 16)
            || (b[0] == 192 && b[1] == 0 && b[2] == 0)
            || (b[0] == 192 && b[1] == 0 && b[2] == 2)
            || (b[0] == 192 && b[1] == 88 && b[2] == 99)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 198 && (b[1] & 0xFE) == 18)
            || (b[0] == 198 && b[1] == 51 && b[2] == 100)
            || (b[0] == 203 && b[1] == 0 && b[2] == 113)
            || b[0] >= 224);
    }

    private static bool IsPublicV6(IPAddress ip, bool allowLoopback)
    {
        if (ip.ScopeId != 0)
        {
            return false;
        }

        if (ip.Equals(IPAddress.IPv6Loopback))
        {
            return allowLoopback;
        }

        var b = ip.GetAddressBytes();
        if ((b[0] & 0xE0) != 0x20)
        {
            return false;
        }

        if (b[0] == 0x20 && b[1] == 0x02)
        {
            return false;
        }

        if (b[0] == 0x3F && b[1] == 0xFF && (b[2] & 0xF0) == 0x00)
        {
            return false;
        }

        if (b[0] != 0x20 || b[1] != 0x01)
        {
            return true;
        }

        return (b[2] & 0xFE) != 0x00
            && !(b[2] == 0x0D && b[3] == 0xB8);
    }
}
