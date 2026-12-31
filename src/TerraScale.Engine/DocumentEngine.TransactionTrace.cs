using System.Diagnostics;
using System.Globalization;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;

namespace TerraScale.Engine;

public sealed class TransactionTrace
{
    private int _runStart;
    private long _clockStart;

    public static readonly TimeSpan WriterBudget =
        int.TryParse(Environment.GetEnvironmentVariable("TS_TRANSACTION_WRITER_BUDGET_MS"), NumberStyles.None, CultureInfo.InvariantCulture, out var ms) && ms > 0
            ? TimeSpan.FromMilliseconds(ms)
            : TimeSpan.FromSeconds(5);

    public TransactionVersions? ExpectedVersions { get; init; }

    public bool Limited { get; init; }

    public bool VersionConflict { get; internal set; }

    public PreconditionFailed? Unmet { get; internal set; }

    internal IReadOnlyList<DateTimeOffset?>? Guards { get; set; }

    public int? Operation { get; private set; }

    public List<(string Queue, long Bytes)>? Enqueues { get; private set; }

    public List<(string Queue, string Lease)>? Acks { get; private set; }

    public QueueFailure? QueueError { get; internal set; }

    internal void RecordEnqueue(string queue, long bytes) => (Enqueues ??= []).Add((queue, bytes));

    internal void RecordAck(string queue, string lease) => (Acks ??= []).Add((queue, lease));

    internal void StartClock() => _clockStart = Stopwatch.GetTimestamp();

    internal void Reach(int index) => Operation = index;

    internal void ReachRun(int startIndex)
    {
        _runStart = startIndex;
        Operation = null;
    }

    internal void ReachInRun(int offset) => Operation = _runStart + offset;

    internal void Leave() => Operation = null;

    internal StorageFailure? Expired() =>
        Limited && Stopwatch.GetElapsedTime(_clockStart) >= WriterBudget ? StorageFailure.TransactionTimedOut(WriterBudget) : null;
}

public sealed partial class DocumentEngine
{
    public ValueTask<TransactionOutcome> ExecuteTransactionAsync(string databaseKey, TransactionRequest request, TransactionTrace trace, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(trace);
        if (ReadTransactionGuards(request, trace) is { } invalid)
        {
            return ValueTask.FromResult<TransactionOutcome>(invalid);
        }

        var observer = Volatile.Read(ref _operationObserver);
        return observer is null ? ExecuteTransactionCoreAsync(databaseKey, request, trace, cancellationToken) : Observed(observer, EngineOperation.Write, Stopwatch.GetTimestamp(), ExecuteTransactionCoreAsync(databaseKey, request, trace, cancellationToken));
    }

    private ValueTask<TransactionOutcome> ExecuteTransactionCoreAsync(
        string databaseKey,
        TransactionRequest request,
        TransactionTrace? trace,
        CancellationToken cancellationToken)
    {
        if (request.Operations is null || request.Operations.Count == 0) { return ValueTask.FromResult<TransactionOutcome>(new EngineValidationFailure("Transaction must contain at least one operation.")); }
        if (request.Operations.Count > MaxTransactionOperations) { return ValueTask.FromResult<TransactionOutcome>(new EngineValidationFailure($"Transaction cannot contain more than {MaxTransactionOperations} operations.")); }
        if (cancellationToken.IsCancellationRequested) { return ValueTask.FromCanceled<TransactionOutcome>(cancellationToken); }

        return TryExecuteTransactionFast(databaseKey, request, trace, cancellationToken, out var fastOutcome)
            ? ValueTask.FromResult(fastOutcome)
            : ExecuteTransactionSlowAsync(databaseKey, request, trace, cancellationToken);
    }

    private readonly struct TransactionResults(int count, bool returnDocuments)
    {
        public List<TransactionResultItem> Items { get; } = new(count);
        public bool ReturnDocuments { get; } = returnDocuments;
    }

    private static TransactionOutcome? RecordAbsent(TransactionResults results, string collection, string id)
    {
        results.Items.Add(new TransactionResultItem(TransactionOpKind.Delete, collection, id, Document: null, Missing: true));
        return null;
    }

    private static TransactionOutcome FailedInRun(TransactionTrace? trace, int offset, TransactionOutcome failure)
    {
        trace?.ReachInRun(offset);
        return failure;
    }

    private static TransactionOutcome? AppendTxItem(
        TransactionResults results,
        List<PendingOp> pendingOps,
        PendingOp pendingOp,
        TransactionOpKind kind,
        string collection,
        string id,
        StoredDocument? doc)
    {
        results.Items.Add(results.ReturnDocuments || doc is null
            ? new TransactionResultItem(kind, collection, id, doc)
            : new TransactionResultItem(kind, collection, id, null, UpdatedAt: doc.UpdatedAt));
        pendingOps.Add(pendingOp);
        return null;
    }
}
