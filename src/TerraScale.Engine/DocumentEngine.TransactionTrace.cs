using System.Diagnostics;
using TerraScale.Engine.Query;

namespace TerraScale.Engine;

public sealed class TransactionTrace
{
    public TransactionVersions? ExpectedVersions { get; init; }

    public bool VersionConflict { get; internal set; }

    public PreconditionFailed? Unmet { get; internal set; }

    internal IReadOnlyList<DateTimeOffset?>? Guards { get; set; }

    public int? Operation { get; private set; }

    internal bool OneByOne { get; set; }

    internal bool RanTogether { get; private set; }

    internal void Reach(int index) => Operation = index;

    internal void ReachRun()
    {
        Operation = null;
        RanTogether = true;
    }

    internal void Leave() => Operation = null;
}

public sealed partial class DocumentEngine
{
    public ValueTask<TransactionOutcome> ExecuteTransactionAsync(string databaseKey, TransactionRequest request, TransactionTrace trace, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(trace);
        var observer = Volatile.Read(ref _operationObserver);
        return observer is null ? ExecuteTracedAsync(databaseKey, request, trace, cancellationToken) : Observed(observer, EngineOperation.Write, Stopwatch.GetTimestamp(), ExecuteTracedAsync(databaseKey, request, trace, cancellationToken));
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

    private async ValueTask<TransactionOutcome> ExecuteTracedAsync(string databaseKey, TransactionRequest request, TransactionTrace trace, CancellationToken cancellationToken)
    {
        if (ReadTransactionGuards(request, trace) is { } invalid)
        {
            return invalid;
        }

        var outcome = await ExecuteTransactionCoreAsync(databaseKey, request, trace, cancellationToken).ConfigureAwait(false);
        if (trace is not { Operation: null, RanTogether: true } || outcome is not (UniqueConstraintFailure or ForeignKeyFailure or EngineValidationFailure))
        {
            return outcome;
        }

        trace.OneByOne = true;
        return await ExecuteTransactionSlowAsync(databaseKey, request, trace, cancellationToken).ConfigureAwait(false);
    }

    private static TransactionOutcome? RecordAbsent(List<TransactionResultItem> results, string collection, string id)
    {
        results.Add(new TransactionResultItem(TransactionOpKind.Delete, collection, id, Document: null, Missing: true));
        return null;
    }
}
