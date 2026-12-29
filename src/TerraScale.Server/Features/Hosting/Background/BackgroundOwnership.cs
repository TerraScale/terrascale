using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using TerraScale.Server.Features.Databases;

namespace TerraScale.Server.Features.Hosting.Background;

internal static class BackgroundOwnership
{
    public static bool IsOwner(
        string appId,
        IReadOnlyList<string> databaseRegions,
        string selfNode,
        string? selfRegionRaw,
        IReadOnlyList<BackgroundPeerNode> peers)
    {
        var selfRegion = DatabaseRegions.NormalizeRegion(selfRegionRaw) ?? "local";
        if (databaseRegions.Count > 0 && !DatabaseRegions.AllowsRegion(databaseRegions, selfRegion))
        {
            return false;
        }

        var bestNode = selfNode;
        var bestScore = Score(appId, selfNode);

        for (var i = 0; i < peers.Count; i++)
        {
            var peer = peers[i];
            if (string.Equals(peer.Node, selfNode, StringComparison.Ordinal))
            {
                continue;
            }

            if (!peer.Reachable && peer.SilentPastThreshold)
            {
                continue;
            }

            var peerRegion = DatabaseRegions.NormalizeRegion(peer.Region) ?? "local";
            if (databaseRegions.Count > 0 && !DatabaseRegions.AllowsRegion(databaseRegions, peerRegion))
            {
                continue;
            }

            var score = Score(appId, peer.Node);
            var cmp = score.CompareTo(bestScore);
            if (cmp < 0 || (cmp == 0 && string.CompareOrdinal(peer.Node, bestNode) < 0))
            {
                bestScore = score;
                bestNode = peer.Node;
            }
        }

        return string.Equals(bestNode, selfNode, StringComparison.Ordinal);
    }

    public static ulong Score(string appId, string nodeId)
    {
        var input = string.Concat(appId, "\n", nodeId);
        Span<byte> utf8 = stackalloc byte[Encoding.UTF8.GetMaxByteCount(input.Length) <= 512 ? 512 : 0];
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        if (utf8.Length > 0)
        {
            var written = Encoding.UTF8.GetBytes(input, utf8);
            SHA256.HashData(utf8[..written], hash);
        }
        else
        {
            SHA256.HashData(Encoding.UTF8.GetBytes(input), hash);
        }

        return BinaryPrimitives.ReadUInt64LittleEndian(hash);
    }
}
