namespace TerraScale.Storage;

public enum ObjectUploadClass
{
    Background,
    Finalizing,
    Customer,
}

public readonly record struct LocalDataSize(long Bytes, long Databases);

public readonly record struct ObjectUploadUsage(
    long WindowBytes,
    long BudgetBytes,
    long WindowPuts,
    long BudgetPuts,
    bool Exhausted,
    long RefusedTotal,
    long CustomerBytes,
    long CustomerPuts,
    DateTimeOffset RetryAt);

public readonly record struct ObjectUploadsExhausted(ObjectUploadUsage Usage);

public readonly record struct ObjectUploadsResumed(ObjectUploadUsage Usage);

public readonly record struct ObjectUploadLedgerLost(string Path);

public readonly record struct ObjectUploadLedgerUnavailable(string Path, string Detail);

public readonly union ObjectUploadNotice(
    ObjectUploadsExhausted,
    ObjectUploadsResumed,
    ObjectUploadLedgerLost,
    ObjectUploadLedgerUnavailable);

internal readonly union ObjectUploadAdmission(ObjectUploadLease, StorageError);

internal sealed class ObjectUploadLease(ObjectUploadBudget budget, ObjectUploadClass kind, long bytes, long puts) : IDisposable
{
    public ObjectUploadClass Kind { get; } = kind;

    public long Bytes { get; set; } = bytes;

    public long Puts { get; set; } = puts;

    public StorageError? Charge(long bytes, bool finalizing) => budget.Charge(this, bytes, finalizing);

    public void Refund(long bytes) => budget.Refund(this, bytes);

    public void Dispose() => budget.Release(this);
}
