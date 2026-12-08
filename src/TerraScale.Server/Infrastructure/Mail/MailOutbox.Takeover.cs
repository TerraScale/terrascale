using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Infrastructure.Mail;

public sealed partial class MailOutbox
{
    private const string SealUnavailableReason = "Email cannot be queued because this node has no master key to seal it.";

    private bool IsReadableHere(MailOutboxRecord record) =>
        record.Body switch
        {
            SealedMailBody sealedBody => string.Equals(sealedBody.KeyId, _store.SealKeyId, StringComparison.Ordinal),
            LegacyMailBody => _store.SealKeyId is not null,
        };

    private bool MayTakeOver(MailOutboxRecord record, DateTimeOffset due, DateTimeOffset now)
    {
        if (due > now - TakeoverGrace)
        {
            return false;
        }

        var peers = _peers.GetSyncStates();
        foreach (var peer in peers)
        {
            if (string.Equals(peer.Node, record.OriginNode, StringComparison.Ordinal) && !IsSilent(peer, now))
            {
                return false;
            }
        }

        if (due <= now - TakeoverGrace - TakeoverGrace)
        {
            return true;
        }

        var self = _engine.NodeId;
        var owner = self;
        var ownerScore = TakeoverScore(record.Id, self);
        foreach (var peer in peers)
        {
            if (!peer.Reachable
                || string.Equals(peer.Node, self, StringComparison.Ordinal)
                || string.Equals(peer.Node, record.OriginNode, StringComparison.Ordinal))
            {
                continue;
            }

            var score = TakeoverScore(record.Id, peer.Node);
            if (score > ownerScore || (score == ownerScore && string.CompareOrdinal(peer.Node, owner) < 0))
            {
                owner = peer.Node;
                ownerScore = score;
            }
        }

        return string.Equals(owner, self, StringComparison.Ordinal);
    }

    private bool IsSilent(PeerSyncState origin, DateTimeOffset now) =>
        !origin.Reachable && (origin.LastSuccessAt ?? _startedAt) <= now - TakeoverGrace;

    private static ulong TakeoverScore(string entryId, string node) =>
        BinaryPrimitives.ReadUInt64BigEndian(SHA256.HashData(Encoding.UTF8.GetBytes($"{entryId}\n{node}")));

    private MailEnqueueOutcome OnSealUnavailable(MailSealUnavailable unavailable)
    {
        LogSealUnavailable(_logger, unavailable.Reason);
        return new MailQueueUnavailable(SealUnavailableReason);
    }

    private async ValueTask FailUnopenableAsync(MailOutboxRecord record, string reason)
    {
        LogUnopenable(_logger, record.Id, reason);
        var failed = await _store.MarkFailedAsync(record.Id, record.Status, record.AttemptCount, reason, CancellationToken.None);
        var failure = failed switch
        {
            MailOutboxRecord => null,
            MailOutboxNotFound => null,
            MailOutboxStorageFailure storage => storage.Message,
        };
        if (failure is not null)
        {
            LogStorageFailed(_logger, failure);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Mail outbox cannot seal or open queued email: {Reason}")]
    private static partial void LogSealUnavailable(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Mail {MailId} failed because its sealed body could not be opened: {Reason}")]
    private static partial void LogUnopenable(ILogger logger, string mailId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Dropped {Count} queued emails older than 7 days that were sealed under a master key this node does not hold")]
    private static partial void LogForeignSealedDropped(ILogger logger, int count);
}
