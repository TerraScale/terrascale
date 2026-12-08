using TerraScale.Engine.Replication;

namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicationCoordinator
{
    public void NotePeerPulled(string databaseKey, string peerNode, long since, long restoreEpoch)
    {
        if (peerNode.Length > 0 && !string.Equals(peerNode, _config.NodeId, StringComparison.Ordinal))
        {
            OpLogHolds.Report(databaseKey, peerNode, since, restoreEpoch);
        }
    }

    private void NoteOpLogHold(string peerNode, DatabaseReplicationSummary remote)
    {
        for (var i = 0; i < remote.PeerCursors.Count; i++)
        {
            var cursor = remote.PeerCursors[i];
            if (string.Equals(cursor.PeerNode, _config.NodeId, StringComparison.Ordinal))
            {
                OpLogHolds.Report(remote.DatabaseKey, peerNode, cursor.LastSeq, remote.RestoreEpoch);
                return;
            }
        }
    }
}
