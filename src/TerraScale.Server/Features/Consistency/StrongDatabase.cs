using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Consistency;

internal sealed class StrongDatabase(string key, string engineKey, string projectId, string databaseId, string name, string? region, long epoch, bool deliversQueues, long startedAt) : IDisposable
{
    public readonly SemaphoreSlim Turn = new(1, 1);
    public readonly SemaphoreSlim LogTurn = new(1, 1);
    public readonly SemaphoreSlim Proof = new(1, 1);
    public readonly SemaphoreSlim Transition = new(1, 1);

    private volatile StrongOwner? _entry;
    private volatile bool _serving;
    private volatile bool _backupSuspect;

    public string Key { get; } = key;
    public string EngineKey { get; } = engineKey;
    public string ProjectId { get; } = projectId;
    public string DatabaseId { get; } = databaseId;
    public string Name { get; } = name;
    public string? Region { get; } = region;
    public string Mode { get; } = region is null ? DatabaseConsistency.Strong : DatabaseConsistency.Regional;
    public long Epoch { get; } = epoch;
    public bool DeliversQueues { get; set; } = deliversQueues;

    public IReadOnlyList<string>? Regions;
    public StrongLog? Log;
    public ulong Revision;
    public long Index;
    public long Attempt;
    public long RestoreEpoch;
    public long LeaseAt;
    public long ProofAt;
    public long PromisedAt = startedAt;
    public StrongOwner? Served;
    public StrongOwner? Adoption;
    public long AdoptingSince;
    public long TriedTerm;
    public long SequenceFloor;
    public long LastOwnSeq;
    public long BehindSince;
    public long StuckSince;
    public long OwnerFailsSince;
    public bool OwnerFails;
    public long PendingOwnSeq;
    public long BackupDownSince;
    public long LastRebalanceAt = startedAt;
    public long LastExistenceCheckAt = startedAt;
    public bool Sealed;
    public bool BackupLost;
    public bool CannotStage;

    public bool SeeksCopy;
    public long SeeksSince;
    public long NoCopySince;
    public long NoCopyLoggedAt;
    public string NoCopyReason = string.Empty;
    public bool Leased;
    public bool Proven;
    public int Ticking;

    public StrongOwner? Entry { get => _entry; set => _entry = value; }

    public void Forget(StrongOwner? asked) => Interlocked.CompareExchange(ref _entry, null, asked);

    public bool Serving { get => _serving; set => _serving = value; }

    public bool BackupSuspect { get => _backupSuspect; set => _backupSuspect = value; }

    public bool HasBackup => !_backupSuspect && _entry?.Backup is not null;

    public bool Matches(DatabaseInfo database) =>
        string.Equals(DatabaseId, database.Id, StringComparison.Ordinal) && database.IsStrong && Epoch == database.ConsistencyEpoch;

    public void Dispose()
    {
        Log?.Dispose();
        Turn.Dispose();
        LogTurn.Dispose();
        Proof.Dispose();
        Transition.Dispose();
    }
}
