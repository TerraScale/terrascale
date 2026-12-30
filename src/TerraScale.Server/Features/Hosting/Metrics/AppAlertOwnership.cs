using TerraScale.Server.Features.Hosting.Background;

namespace TerraScale.Server.Features.Hosting.Metrics;

internal static class AppAlertOwnership
{
    public static bool IsOwner(string appId, string selfNode, IReadOnlyList<AppAlertPeerNode> peers)
    {
        var bestNode = selfNode;
        var bestScore = BackgroundOwnership.Score(appId, selfNode);

        for (var i = 0; i < peers.Count; i++)
        {
            var peer = peers[i];
            if (string.Equals(peer.Node, selfNode, StringComparison.Ordinal) || !peer.Reachable)
            {
                continue;
            }

            var score = BackgroundOwnership.Score(appId, peer.Node);
            var cmp = score.CompareTo(bestScore);
            if (cmp < 0 || (cmp == 0 && string.CompareOrdinal(peer.Node, bestNode) < 0))
            {
                bestScore = score;
                bestNode = peer.Node;
            }
        }

        return string.Equals(bestNode, selfNode, StringComparison.Ordinal);
    }
}
