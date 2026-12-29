using System.Net;
using System.Net.Sockets;
using TerraScale.Hosting;
using TerraScale.Server.Features.Functions.Egress;

namespace TerraScale.Server.Features.Hosting.Outbound;

public delegate ValueTask<IPAddress[]> ResolveHostAddresses(string host, CancellationToken cancellationToken);

public sealed record AppEgressPolicy(
    IReadOnlyDictionary<string, IPAddress> TestHosts,
    IReadOnlySet<IPEndPoint> TestEndpoints,
    int MaxConcurrentPerApp = 256,
    int MaxConnectionsPerServer = 256,
    TimeSpan? ConnectTimeout = null,
    TimeSpan? PooledConnectionLifetime = null,
    TimeSpan? PooledConnectionIdleTimeout = null,
    int MaxResponseHeadersLengthKb = 64)
{
    public static AppEgressPolicy Production { get; } = new(
        new Dictionary<string, IPAddress>(StringComparer.OrdinalIgnoreCase),
        new HashSet<IPEndPoint>());

    public static bool ReadTestOverrides() =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(OutboundGuard.TestHostsVariable))
        || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(OutboundGuard.TestEndpointsVariable));

    public static AppEgressPolicy FromEnvironment(bool isProduction) =>
        isProduction ? Production : ReadTestPolicy();

    public static AppEgressPolicy ReadTestPolicy()
    {
        var hosts = new Dictionary<string, IPAddress>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in Split(Environment.GetEnvironmentVariable(OutboundGuard.TestHostsVariable)))
        {
            if (pair.Split('=', 2) is [var name, var address] && IPAddress.TryParse(address, out var ip))
            {
                var normalized = name.Trim().TrimEnd('.').ToLowerInvariant();
                if (normalized.Length > 0)
                {
                    hosts[normalized] = ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
                }
            }
        }

        var endpoints = new HashSet<IPEndPoint>();
        foreach (var value in Split(Environment.GetEnvironmentVariable(OutboundGuard.TestEndpointsVariable)))
        {
            if (IPEndPoint.TryParse(value, out var endpoint))
            {
                var ip = endpoint.Address.IsIPv4MappedToIPv6 ? endpoint.Address.MapToIPv4() : endpoint.Address;
                endpoints.Add(new IPEndPoint(ip, endpoint.Port));
            }
        }

        return Production with { TestHosts = hosts, TestEndpoints = endpoints };
    }

    private static string[] Split(string? value) =>
        value?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
}

public sealed record OutboundAllowed(Uri Uri);
public readonly union OutboundCheckResult(OutboundAllowed, HostFailure);

public sealed record OutboundResolved(IPAddress[] Addresses);
public readonly union OutboundResolveResult(OutboundResolved, HostFailure);

internal sealed class OutboundFailureException(HostFailure failure) : IOException(failure.Message)
{
    public HostFailure Failure { get; } = failure;
}

public sealed class OutboundGuard
{
    public const int MaxUrlLength = 2048;
    public const string TestHostsVariable = "TS_APPS_EGRESS_TEST_HOSTS";
    public const string TestEndpointsVariable = "TS_APPS_EGRESS_TEST_ENDPOINTS";

    private static readonly HashSet<string> MetadataHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "metadata",
        "metadata.goog",
        "metadata.google.internal",
        "metadata.azure.internal",
        "instance-data",
        "instance-data.ec2.internal",
    };

    private static readonly ResolveHostAddresses SystemResolver =
        static (host, ct) => new ValueTask<IPAddress[]>(Dns.GetHostAddressesAsync(host, ct));

    private readonly AppEgressPolicy policy;
    private readonly Func<IReadOnlyList<(IPAddress Network, int Prefix)>> deniedNetworks;
    private readonly ResolveHostAddresses resolver;

    public OutboundGuard(
        AppEgressPolicy policy,
        Func<IReadOnlyList<(IPAddress Network, int Prefix)>> deniedNetworks,
        ResolveHostAddresses? resolver = null)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(deniedNetworks);
        this.policy = policy;
        this.deniedNetworks = deniedNetworks;
        this.resolver = resolver ?? SystemResolver;
    }

    public AppEgressPolicy Policy => policy;

    public OutboundCheckResult ValidateUrl(string? url, IReadOnlyList<string> allow)
    {
        ArgumentNullException.ThrowIfNull(allow);
        if (string.IsNullOrWhiteSpace(url))
        {
            return HostFailure.Invalid("The target URL is required.");
        }

        var trimmed = url.Trim();
        if (trimmed.Length > MaxUrlLength)
        {
            return HostFailure.Invalid($"The target URL must be at most {MaxUrlLength} characters.");
        }

        if (ContainsControlChars(trimmed))
        {
            return HostFailure.Invalid("The target URL contains invalid characters.");
        }

        if (trimmed.Contains('#'))
        {
            return HostFailure.Invalid("The target URL must not contain a fragment.");
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return HostFailure.Invalid("The target URL must be an absolute URL.");
        }

        if (uri.Scheme == Uri.UriSchemeFile && !trimmed.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            return HostFailure.Invalid("The target URL must be an absolute URL.");
        }

        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
        {
            return HostFailure.Blocked("Only https URLs are allowed.");
        }

        if (uri.UserInfo.Length > 0)
        {
            return HostFailure.Invalid("The target URL must not contain credentials.");
        }

        if (uri.Fragment.Length > 0)
        {
            return HostFailure.Invalid("The target URL must not contain a fragment.");
        }

        if (uri.HostNameType is UriHostNameType.Unknown or UriHostNameType.Basic || uri.IdnHost.Length == 0)
        {
            return HostFailure.Invalid("The target URL host is invalid.");
        }

        if (uri.Port is < 1 or > 65535)
        {
            return HostFailure.Invalid("The target URL port is invalid.");
        }

        var host = NormalizeHost(uri.IdnHost);
        if (host.Length == 0)
        {
            return HostFailure.Invalid("The target URL host is invalid.");
        }

        var isIpLiteral = uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6
            || IPAddress.TryParse(host, out _)
            || IsNumericHost(host);

        var isTestEndpoint = IsTestEndpoint(host, uri.Port);
        var isTestMapped = !isIpLiteral && IsTestMappedEndpoint(host, uri.Port);

        if (uri.Scheme == Uri.UriSchemeHttp && !isTestEndpoint && !isTestMapped)
        {
            return HostFailure.Blocked("Only https URLs are allowed.");
        }

        if (isIpLiteral && !isTestEndpoint)
        {
            return HostFailure.Blocked("IP literal targets are not allowed.");
        }

        if (!isTestEndpoint && IsBlockedHostName(host))
        {
            return HostFailure.Blocked("The target host is not allowed.");
        }

        if (!MatchesAllowlist(host, uri.Port, allow))
        {
            return HostFailure.Blocked("The target host or port is not in the manifest allowlist.");
        }

        return new OutboundAllowed(uri);
    }

    public async ValueTask<OutboundResolveResult> ResolveAsync(string host, int port, CancellationToken cancellationToken)
    {
        var normalized = NormalizeHost(host);
        if (normalized.Length == 0)
        {
            return HostFailure.Blocked("The target host is not allowed.");
        }

        IPAddress[] addresses;
        var literal = IPAddress.TryParse(normalized, out var parsed) ? parsed : null;
        var explicitTestTarget = false;
        if (literal is not null)
        {
            addresses = [literal];
            explicitTestTarget = true;
        }
        else if (policy.TestHosts.TryGetValue(normalized, out var mapped))
        {
            addresses = [mapped];
            explicitTestTarget = true;
        }
        else
        {
            try
            {
                addresses = await resolver(normalized, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return HostFailure.Timeout();
            }
            catch (Exception)
            {
                return HostFailure.Upstream("The target host could not be resolved.");
            }
        }

        if (addresses.Length == 0)
        {
            return HostFailure.Blocked("The target host has no allowed address.");
        }

        var denied = deniedNetworks();
        var validated = new IPAddress[addresses.Length];
        for (var i = 0; i < addresses.Length; i++)
        {
            var raw = addresses[i];
            if (raw.AddressFamily == AddressFamily.InterNetworkV6 && raw.ScopeId != 0)
            {
                return HostFailure.Blocked("The target host resolved to a blocked address.");
            }

            var ip = raw.IsIPv4MappedToIPv6 ? raw.MapToIPv4() : raw;
            var exactTest = explicitTestTarget && policy.TestEndpoints.Contains(new IPEndPoint(ip, port));
            if (!exactTest && !IsAllowedAddress(ip, denied))
            {
                return HostFailure.Blocked("The target host resolved to a blocked address.");
            }

            validated[i] = ip;
        }

        return new OutboundResolved(validated);
    }

    public async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var endpoint = context.DnsEndPoint;
        var resolved = await ResolveAsync(endpoint.Host, endpoint.Port, cancellationToken).ConfigureAwait(false);
        var addresses = resolved switch
        {
            OutboundResolved ok => ok.Addresses,
            HostFailure failure => throw new OutboundFailureException(failure),
        };

        for (var i = 0; i < addresses.Length; i++)
        {
            var address = addresses[i];
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, endpoint.Port), cancellationToken).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException)
            {
                socket.Dispose();
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw new HttpRequestException(HttpRequestError.ConnectionError, "The upstream connection failed.");
    }

    public static bool IsAllowedAddress(IPAddress address, IReadOnlyList<(IPAddress Network, int Prefix)> extraDenied)
    {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentNullException.ThrowIfNull(extraDenied);

        if (address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0)
        {
            return false;
        }

        var ip = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        var allowed = ip.AddressFamily switch
        {
            AddressFamily.InterNetwork => IsPublicV4(ip.GetAddressBytes()),
            AddressFamily.InterNetworkV6 => IsPublicV6(ip),
            _ => false,
        };

        if (!allowed)
        {
            return false;
        }

        for (var i = 0; i < extraDenied.Count; i++)
        {
            var (network, prefix) = extraDenied[i];
            var unwrappedNetwork = network.IsIPv4MappedToIPv6 ? network.MapToIPv4() : network;
            if (EgressAddresses.InNetwork(ip, unwrappedNetwork, prefix))
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsBlockedHostName(string host)
    {
        var normalized = NormalizeHost(host);
        if (normalized.Length == 0)
        {
            return true;
        }

        return normalized.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("internal", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith(".internal", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("local", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || MetadataHosts.Contains(normalized);
    }

    public static bool MatchesAllowlist(string host, int port, IReadOnlyList<string> allow)
    {
        var normalizedHost = NormalizeHost(host);
        if (normalizedHost.Length == 0 || port is < 1 or > 65535)
        {
            return false;
        }

        for (var i = 0; i < allow.Count; i++)
        {
            if (!TryParseAllowEntry(allow[i], out var pattern, out var entryPort))
            {
                continue;
            }

            if (port != entryPort)
            {
                continue;
            }

            if (pattern.StartsWith("*.", StringComparison.Ordinal))
            {
                var domain = pattern[2..];
                if (domain.Length > 0
                    && !domain.Contains('*')
                    && domain.Contains('.')
                    && normalizedHost.Length > domain.Length + 1
                    && !normalizedHost.AsSpan(0, normalizedHost.Length - domain.Length - 1).Contains('.')
                    && normalizedHost.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            else if (normalizedHost.Equals(pattern, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static string NormalizeHost(string host)
    {
        var trimmed = host.Trim();
        if (trimmed.Length > 1 && trimmed[0] == '[' && trimmed[^1] == ']')
        {
            trimmed = trimmed[1..^1];
        }

        return trimmed.TrimEnd('.').ToLowerInvariant();
    }

    private bool IsTestEndpoint(string normalizedHost, int port)
    {
        if (policy.TestEndpoints.Count == 0)
        {
            return false;
        }

        if (!IPAddress.TryParse(normalizedHost, out var ip))
        {
            return false;
        }

        var unwrapped = ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
        return policy.TestEndpoints.Contains(new IPEndPoint(unwrapped, port));
    }

    private bool IsTestMappedEndpoint(string normalizedHost, int port)
    {
        if (policy.TestEndpoints.Count == 0 || !policy.TestHosts.TryGetValue(normalizedHost, out var mapped))
        {
            return false;
        }

        var unwrapped = mapped.IsIPv4MappedToIPv6 ? mapped.MapToIPv4() : mapped;
        return policy.TestEndpoints.Contains(new IPEndPoint(unwrapped, port));
    }

    private static bool TryParseAllowEntry(string? raw, out string pattern, out int port)
    {
        pattern = string.Empty;
        port = 443;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var entry = raw.Trim().ToLowerInvariant();
        if (entry[0] == '[')
        {
            var close = entry.IndexOf(']');
            if (close < 0)
            {
                return false;
            }

            pattern = entry[1..close].TrimEnd('.');
            if (close + 1 < entry.Length)
            {
                if (entry[close + 1] != ':' || !int.TryParse(entry[(close + 2)..], out port) || port is < 1 or > 65535)
                {
                    return false;
                }
            }

            return pattern.Length > 0;
        }

        var colon = entry.IndexOf(':');
        if (colon >= 0)
        {
            if (entry.IndexOf(':', colon + 1) >= 0)
            {
                return false;
            }

            if (!int.TryParse(entry[(colon + 1)..], out port) || port is < 1 or > 65535)
            {
                return false;
            }

            pattern = entry[..colon].TrimEnd('.');
        }
        else
        {
            pattern = entry.TrimEnd('.');
        }

        return pattern.Length > 0;
    }

    private static bool IsPublicV4(byte[] b) => !(
        b[0] == 0
        || b[0] == 10
        || (b[0] == 100 && (b[1] & 0xC0) == 64)
        || b[0] == 127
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

    private static bool IsPublicV6(IPAddress ip)
    {
        if (ip.ScopeId != 0)
        {
            return false;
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

        if (b[0] == 0x20 && b[1] == 0x01)
        {
            if ((b[2] & 0xFE) == 0x00)
            {
                return false;
            }

            if (b[2] == 0x0D && b[3] == 0xB8)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsNumericHost(string host)
    {
        if (host.Length == 0)
        {
            return false;
        }

        var sawDigit = false;
        for (var i = 0; i < host.Length; i++)
        {
            var c = host[i];
            if (c is >= '0' and <= '9')
            {
                sawDigit = true;
            }
            else if (c != '.')
            {
                return false;
            }
        }

        return sawDigit;
    }

    private static bool ContainsControlChars(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c < 0x20 || c == 0x7F)
            {
                return true;
            }
        }

        return false;
    }
}
