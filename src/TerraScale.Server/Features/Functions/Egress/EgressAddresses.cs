using System.Net;
using System.Net.Sockets;

namespace TerraScale.Server.Features.Functions.Egress;

public static class EgressAddresses
{
    private static readonly (IPAddress Network, int Prefix)[] Denied =
    [
        (IPAddress.Parse("0.0.0.0"), 8),
        (IPAddress.Parse("10.0.0.0"), 8),
        (IPAddress.Parse("100.64.0.0"), 10),
        (IPAddress.Parse("127.0.0.0"), 8),
        (IPAddress.Parse("169.254.0.0"), 16),
        (IPAddress.Parse("172.16.0.0"), 12),
        (IPAddress.Parse("192.0.0.0"), 24),
        (IPAddress.Parse("192.0.2.0"), 24),
        (IPAddress.Parse("192.88.99.0"), 24),
        (IPAddress.Parse("192.168.0.0"), 16),
        (IPAddress.Parse("198.18.0.0"), 15),
        (IPAddress.Parse("198.51.100.0"), 24),
        (IPAddress.Parse("203.0.113.0"), 24),
        (IPAddress.Parse("224.0.0.0"), 4),
        (IPAddress.Parse("240.0.0.0"), 4),
        (IPAddress.Parse("::"), 96),
        (IPAddress.Parse("::1"), 128),
        (IPAddress.Parse("::ffff:0:0:0"), 96),
        (IPAddress.Parse("100::"), 64),
        (IPAddress.Parse("2001::"), 23),
        (IPAddress.Parse("2001:db8::"), 32),
        (IPAddress.Parse("3fff::"), 20),
        (IPAddress.Parse("5f00::"), 16),
        (IPAddress.Parse("fc00::"), 7),
        (IPAddress.Parse("fe80::"), 10),
        (IPAddress.Parse("fec0::"), 10),
        (IPAddress.Parse("ff00::"), 8),
    ];

    private static readonly IPAddress Nat64 = IPAddress.Parse("64:ff9b::");
    private static readonly IPAddress Nat64Local = IPAddress.Parse("64:ff9b:1::");
    private static readonly IPAddress SixToFour = IPAddress.Parse("2002::");

    public static bool IsPublic(IPAddress address, IReadOnlyList<(IPAddress Network, int Prefix)> extra)
    {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentNullException.ThrowIfNull(extra);
        if (address.IsIPv4MappedToIPv6)
        {
            return IsPublic(address.MapToIPv4(), extra);
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (InNetwork(address, Nat64, 96) || InNetwork(address, Nat64Local, 48))
            {
                return IsPublic(new IPAddress(address.GetAddressBytes().AsSpan(12, 4)), extra);
            }

            if (InNetwork(address, SixToFour, 16))
            {
                return IsPublic(new IPAddress(address.GetAddressBytes().AsSpan(2, 4)), extra);
            }

            if (address.ScopeId != 0)
            {
                return false;
            }
        }

        foreach (var (network, prefix) in Denied)
        {
            if (InNetwork(address, network, prefix))
            {
                return false;
            }
        }

        foreach (var (network, prefix) in extra)
        {
            if (InNetwork(address, network, prefix))
            {
                return false;
            }
        }

        return true;
    }

    public static bool InNetwork(IPAddress address, IPAddress network, int prefix)
    {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentNullException.ThrowIfNull(network);
        if (address.AddressFamily != network.AddressFamily)
        {
            return false;
        }

        Span<byte> left = stackalloc byte[16];
        Span<byte> right = stackalloc byte[16];
        address.TryWriteBytes(left, out var length);
        network.TryWriteBytes(right, out _);
        var bits = Math.Min(prefix, length * 8);
        var whole = bits / 8;
        if (!left[..whole].SequenceEqual(right[..whole]))
        {
            return false;
        }

        var rest = bits % 8;
        if (rest == 0)
        {
            return true;
        }

        var mask = (byte)(0xFF << (8 - rest));
        return (left[whole] & mask) == (right[whole] & mask);
    }
}
