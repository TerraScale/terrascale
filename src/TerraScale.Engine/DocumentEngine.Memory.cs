using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public interface IDatabaseOpeningGate
{
    ValueTask<IDisposable?> EnterAsync(CancellationToken cancellationToken);
}

public sealed partial class DocumentEngine
{
    private IDatabaseOpeningGate? _openingGate;

    public int OpenDatabases => _hot.Count;

    public bool IsOpen(string databaseKey) => _hot.IsHot(databaseKey);

    public void UseOpeningGate(IDatabaseOpeningGate? gate) => Volatile.Write(ref _openingGate, gate);

    public int CloseLeastUsed(int max, TimeSpan unusedFor, Func<string, bool> keep)
    {
        ArgumentNullException.ThrowIfNull(keep);
        var unusedSince = timeProvider.GetTimestamp() - (long)(unusedFor.TotalSeconds * timeProvider.TimestampFrequency);
        var evicted = new List<DbLeaseSlot>();
        _hot.CloseLeastUsed(max, unusedSince, key => IsPlatformDatabaseKey(key) || keep(key), evicted);
        ReleaseEvicted(evicted);
        return evicted.Count;
    }

    public static void ReturnFreeMemory() => NativeAllocator.ReturnFreeMemory();

    private ValueTask<IDisposable?> EnterOpeningAsync(string databaseKey, CancellationToken cancellationToken) =>
        Volatile.Read(ref _openingGate) is { } gate && !IsPlatformDatabaseKey(databaseKey)
            ? gate.EnterAsync(cancellationToken)
            : ValueTask.FromResult<IDisposable?>(null);
}
