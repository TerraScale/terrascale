using System.Net;
using System.Net.Sockets;

namespace TerraScale.Server.Features.Webhooks;

public sealed class WebhookSsrfGuard(WebhookConfig config)
{
    public const int MaxUrlLength = 2048;

    public const string BlockedPrefix = "Blocked by webhook SSRF guard";

    public bool AllowLoopback => config.AllowLoopback;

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
            return Check([literal], bare);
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
            : Check(addresses, bare);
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

    public bool IsAllowedAddress(IPAddress address) => IsPublicAddress(address, config.AllowLoopback);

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

    private SsrfResolveOutcome Check(IPAddress[] addresses, string host)
    {
        var unwrapped = new IPAddress[addresses.Length];
        for (var i = 0; i < addresses.Length; i++)
        {
            var ip = addresses[i].IsIPv4MappedToIPv6 ? addresses[i].MapToIPv4() : addresses[i];
            if (!IsPublicAddress(ip, config.AllowLoopback))
            {
                return new SsrfBlocked($"Webhook host '{host}' resolves to non-public address {ip}.");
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
        if (ip.Equals(IPAddress.IPv6Loopback))
        {
            return allowLoopback;
        }

        if (ip.Equals(IPAddress.IPv6Any))
        {
            return false;
        }

        var b = ip.GetAddressBytes();
        if (b[0] == 0xFF || (b[0] & 0xFE) == 0xFC || (b[0] == 0xFE && (b[1] & 0xC0) is 0x80 or 0xC0))
        {
            return false;
        }

        if (IsZero(b, 0, 12))
        {
            return false;
        }

        if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B && IsZero(b, 4, 8))
        {
            return IsPublicV4([b[12], b[13], b[14], b[15]], allowLoopback: false);
        }

        if (b[0] == 0x20 && b[1] == 0x02)
        {
            return IsPublicV4([b[2], b[3], b[4], b[5]], allowLoopback: false);
        }

        if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x00)
        {
            return false;
        }

        return !(b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0D && b[3] == 0xB8);
    }

    private static bool IsZero(byte[] bytes, int start, int count)
    {
        for (var i = start; i < start + count; i++)
        {
            if (bytes[i] != 0)
            {
                return false;
            }
        }

        return true;
    }
}
