using TerraScale.Engine.Replication;

namespace TerraScale.Server.Features.Consistency;

public static class DatabaseConsistency
{
    public const string Eventual = "eventual";
    public const string Regional = "regional";
    public const string Strong = "strong";

    public static bool IsKnown(string value) => value is Eventual or Regional or Strong;
}

public sealed record StrongOwner(
    long Term,
    string Owner,
    string Incarnation,
    string? Backup,
    string ProjectId,
    string DatabaseId,
    string DatabaseName,
    string? Former = null,
    long FormerTerm = 0,
    string? FormerNeeds = null,
    string? Region = null)
{
    public bool Includes(string node) =>
        string.Equals(Owner, node, StringComparison.Ordinal)
        || string.Equals(Backup, node, StringComparison.Ordinal)
        || string.Equals(Former, node, StringComparison.Ordinal);
}

public sealed record StrongRecord(
    long Term,
    long Index,
    long Attempt,
    string Owner,
    long RestoreEpoch,
    IReadOnlyList<OpLogEntry> Entries,
    long BasedOn = 0);

public sealed record StrongAppendRequest(string Key, StrongRecord Record);

public sealed record StrongRenewRequest(string Key, long Term);

public sealed record StrongSyncRequest(string Key, StrongOwner Next, long LastSeq, long SequenceFloor, long RestoreEpoch, long Index, bool Join, long LogLife, bool Reread = false);

public sealed record StrongTakeOverRequest(string Key, StrongOwner Current, ulong Revision, long Index, bool GivenUp = false);

public sealed record StrongMoveRequest(string Key, string ToNode);

public sealed record StrongPeerAnswer(bool Ok, string Reason = "", long Cursor = 0, StrongOwner? Entry = null, long LogLife = 0);

public sealed record StrongLogLife(string EngineKey, long Life);

public sealed record StrongLogLivesRequest(string Node, IReadOnlyList<StrongLogLife> Logs);

public sealed record StrongPing(string Incarnation, bool Accepts);

public sealed record StrongKnown(StrongOwner? Entry, StrongOwner? Candidate);

public sealed record StrongOwnerMoveRequest(string ProjectId, string Database, string ToNode);

public sealed record StrongOwnerView(string ProjectId, string Database, string Owner, string? Backup, long Term);

internal static class StrongReasons
{
    public const string Sealed = "sealed";
    public const string NotMember = "not_member";
    public const string Stale = "stale";
    public const string Gap = "gap";
    public const string CursorAhead = "cursor_ahead";
    public const string NotSynced = "not_synced";
    public const string Refused = "refused";
    public const string Behind = "behind";
}

public readonly record struct StrongEntryWritten(StrongOwner Entry, ulong Revision);

public readonly record struct StrongEntryFound(StrongOwner Entry, ulong Revision);

public readonly record struct StrongEntryMissing(ulong? TombstoneRevision);

public readonly record struct StrongStoreUnreachable(string Reason);

public readonly union StrongEntryOutcome(StrongEntryWritten, StrongEntryFound, StrongEntryMissing, StrongStoreUnreachable)
{
    public StrongEntryFound? Seen => this switch
    {
        StrongEntryWritten written => new StrongEntryFound(written.Entry, written.Revision),
        StrongEntryFound found => found,
        StrongEntryMissing => null,
        StrongStoreUnreachable => null,
    };
}

public readonly record struct StrongServedHere;

public readonly record struct StrongForwarded;

public readonly record struct StrongNotServed(IResult Result);

public readonly union StrongRoute(StrongServedHere, StrongForwarded, StrongNotServed);

public readonly record struct StrongAppendAccepted;

public readonly record struct StrongAppendRejected(string Reason);

public readonly record struct StrongAppendUnsent;

public readonly record struct StrongAppendUnknown;

public readonly union StrongAppendOutcome(StrongAppendAccepted, StrongAppendRejected, StrongAppendUnsent, StrongAppendUnknown);
