using System.Buffers;
using System.Diagnostics;
using System.Text.Json;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine;

public enum EngineOperation
{
    Read,
    Write,
}

public sealed partial class DocumentEngine
{
    private Action<EngineOperation, long>? _operationObserver;

    public Action<EngineOperation, long>? OperationObserver
    {
        get => Volatile.Read(ref _operationObserver);
        set => Volatile.Write(ref _operationObserver, value);
    }

    public ValueTask<GetDocumentOutcome> GetDocumentAsync(string databaseKey, string collectionName, string id, IReadOnlyList<IncludeSpec>? include = null, IReadOnlyList<string>? select = null, CancellationToken cancellationToken = default)
    {
        var observer = Volatile.Read(ref _operationObserver);
        return observer is null ? GetDocumentCoreAsync(databaseKey, collectionName, id, include, select, cancellationToken) : Observed(observer, EngineOperation.Read, Stopwatch.GetTimestamp(), GetDocumentCoreAsync(databaseKey, collectionName, id, include, select, cancellationToken));
    }

    public ValueTask<DirectJsonReadOutcome> WriteDocumentJsonAsync(string databaseKey, string collectionName, string id, IBufferWriter<byte> destination, IReadOnlyList<IncludeSpec>? include = null, IReadOnlyList<string>? select = null, CancellationToken cancellationToken = default)
    {
        var observer = Volatile.Read(ref _operationObserver);
        return observer is null ? WriteDocumentJsonCoreAsync(databaseKey, collectionName, id, destination, include, select, cancellationToken) : Observed(observer, EngineOperation.Read, Stopwatch.GetTimestamp(), WriteDocumentJsonCoreAsync(databaseKey, collectionName, id, destination, include, select, cancellationToken));
    }

    public ValueTask<QueryDocumentsOutcome> QueryAsync(string databaseKey, string collectionName, QueryRequest request, CancellationToken cancellationToken = default)
    {
        var observer = Volatile.Read(ref _operationObserver);
        return observer is null ? QueryCoreAsync(databaseKey, collectionName, request, cancellationToken) : Observed(observer, EngineOperation.Read, Stopwatch.GetTimestamp(), QueryCoreAsync(databaseKey, collectionName, request, cancellationToken));
    }

    public ValueTask<DirectJsonReadOutcome> WriteQueryJsonAsync(string databaseKey, string collectionName, QueryRequest request, IBufferWriter<byte> destination, CancellationToken cancellationToken = default)
    {
        var observer = Volatile.Read(ref _operationObserver);
        return observer is null ? WriteQueryJsonCoreAsync(databaseKey, collectionName, request, destination, cancellationToken) : Observed(observer, EngineOperation.Read, Stopwatch.GetTimestamp(), WriteQueryJsonCoreAsync(databaseKey, collectionName, request, destination, cancellationToken));
    }

    public ValueTask<CountDocumentsOutcome> CountDocumentsAsync(string databaseKey, string collectionName, FilterNode? where = null, CancellationToken cancellationToken = default)
    {
        var observer = Volatile.Read(ref _operationObserver);
        return observer is null ? CountDocumentsCoreAsync(databaseKey, collectionName, where, cancellationToken) : Observed(observer, EngineOperation.Read, Stopwatch.GetTimestamp(), CountDocumentsCoreAsync(databaseKey, collectionName, where, cancellationToken));
    }

    public ValueTask<AggregateDocumentsOutcome> AggregateAsync(string databaseKey, string collectionName, AggregateRequest request, CancellationToken cancellationToken = default)
    {
        var observer = Volatile.Read(ref _operationObserver);
        return observer is null ? AggregateCoreAsync(databaseKey, collectionName, request, cancellationToken) : Observed(observer, EngineOperation.Read, Stopwatch.GetTimestamp(), AggregateCoreAsync(databaseKey, collectionName, request, cancellationToken));
    }

    public ValueTask<DirectJsonReadOutcome> WriteAggregateJsonAsync(string databaseKey, string collectionName, AggregateRequest request, IBufferWriter<byte> destination, CancellationToken cancellationToken = default)
    {
        var observer = Volatile.Read(ref _operationObserver);
        return observer is null ? WriteAggregateJsonCoreAsync(databaseKey, collectionName, request, destination, cancellationToken) : Observed(observer, EngineOperation.Read, Stopwatch.GetTimestamp(), WriteAggregateJsonCoreAsync(databaseKey, collectionName, request, destination, cancellationToken));
    }

    public ValueTask<QueryDocumentsOutcome> SearchAsync(string databaseKey, string collectionName, SearchRequest request, CancellationToken cancellationToken = default)
    {
        var observer = Volatile.Read(ref _operationObserver);
        return observer is null ? SearchCoreAsync(databaseKey, collectionName, request, cancellationToken) : Observed(observer, EngineOperation.Read, Stopwatch.GetTimestamp(), SearchCoreAsync(databaseKey, collectionName, request, cancellationToken));
    }

    public ValueTask<DirectJsonReadOutcome> WriteSearchJsonAsync(string databaseKey, string collectionName, SearchRequest request, IBufferWriter<byte> destination, CancellationToken cancellationToken = default)
    {
        var observer = Volatile.Read(ref _operationObserver);
        return observer is null ? WriteSearchJsonCoreAsync(databaseKey, collectionName, request, destination, cancellationToken) : Observed(observer, EngineOperation.Read, Stopwatch.GetTimestamp(), WriteSearchJsonCoreAsync(databaseKey, collectionName, request, destination, cancellationToken));
    }

    public ValueTask<VectorSearchOutcome> VectorSearchAsync(string databaseKey, string collectionName, VectorSearchRequest request, CancellationToken cancellationToken = default)
    {
        var observer = Volatile.Read(ref _operationObserver);
        return observer is null ? VectorSearchCoreAsync(databaseKey, collectionName, request, cancellationToken) : Observed(observer, EngineOperation.Read, Stopwatch.GetTimestamp(), VectorSearchCoreAsync(databaseKey, collectionName, request, cancellationToken));
    }

    public ValueTask<WriteDocumentOutcome> InsertDocumentAsync(string databaseKey, string collectionName, JsonElement payload, string? explicitId = null, CancellationToken cancellationToken = default)
    {
        var observer = Volatile.Read(ref _operationObserver);
        return observer is null ? InsertDocumentCoreAsync(databaseKey, collectionName, payload, explicitId, cancellationToken) : Observed(observer, EngineOperation.Write, Stopwatch.GetTimestamp(), InsertDocumentCoreAsync(databaseKey, collectionName, payload, explicitId, cancellationToken));
    }

    public ValueTask<WriteDocumentOutcome> UpdateDocumentAsync(string databaseKey, string collectionName, string id, JsonElement payload, bool partial = true, CancellationToken cancellationToken = default)
    {
        var observer = Volatile.Read(ref _operationObserver);
        return observer is null ? UpdateDocumentCoreAsync(databaseKey, collectionName, id, payload, partial, cancellationToken) : Observed(observer, EngineOperation.Write, Stopwatch.GetTimestamp(), UpdateDocumentCoreAsync(databaseKey, collectionName, id, payload, partial, cancellationToken));
    }

    public ValueTask<WriteDocumentOutcome> UpsertDocumentAsync(string databaseKey, string collectionName, string id, JsonElement payload, CancellationToken cancellationToken = default)
    {
        var observer = Volatile.Read(ref _operationObserver);
        return observer is null ? UpsertDocumentCoreAsync(databaseKey, collectionName, id, payload, cancellationToken) : Observed(observer, EngineOperation.Write, Stopwatch.GetTimestamp(), UpsertDocumentCoreAsync(databaseKey, collectionName, id, payload, cancellationToken));
    }

    public ValueTask<DeleteDocumentOutcome> DeleteDocumentAsync(string databaseKey, string collectionName, string id, CancellationToken cancellationToken = default)
    {
        var observer = Volatile.Read(ref _operationObserver);
        return observer is null ? DeleteDocumentCoreAsync(databaseKey, collectionName, id, cancellationToken) : Observed(observer, EngineOperation.Write, Stopwatch.GetTimestamp(), DeleteDocumentCoreAsync(databaseKey, collectionName, id, cancellationToken));
    }

    public ValueTask<TransactionOutcome> ExecuteTransactionAsync(string databaseKey, TransactionRequest request, CancellationToken cancellationToken = default)
    {
        var observer = Volatile.Read(ref _operationObserver);
        return observer is null ? ExecuteTransactionCoreAsync(databaseKey, request, trace: null, cancellationToken) : Observed(observer, EngineOperation.Write, Stopwatch.GetTimestamp(), ExecuteTransactionCoreAsync(databaseKey, request, trace: null, cancellationToken));
    }

    public ValueTask<ConditionalWriteOutcome> UpdateDocumentConditionalAsync(string databaseKey, string collectionName, string id, JsonElement payload, bool partial, string? expectedUpdatedAt, CancellationToken cancellationToken = default)
    {
        var observer = Volatile.Read(ref _operationObserver);
        return observer is null ? UpdateDocumentConditionalCoreAsync(databaseKey, collectionName, id, payload, partial, expectedUpdatedAt, cancellationToken) : Observed(observer, EngineOperation.Write, Stopwatch.GetTimestamp(), UpdateDocumentConditionalCoreAsync(databaseKey, collectionName, id, payload, partial, expectedUpdatedAt, cancellationToken));
    }

    public ValueTask<ConditionalDeleteOutcome> DeleteDocumentConditionalAsync(string databaseKey, string collectionName, string id, string? expectedUpdatedAt, CancellationToken cancellationToken = default)
    {
        var observer = Volatile.Read(ref _operationObserver);
        return observer is null ? DeleteDocumentConditionalCoreAsync(databaseKey, collectionName, id, expectedUpdatedAt, cancellationToken) : Observed(observer, EngineOperation.Write, Stopwatch.GetTimestamp(), DeleteDocumentConditionalCoreAsync(databaseKey, collectionName, id, expectedUpdatedAt, cancellationToken));
    }

    public ValueTask<ConditionalTransactionOutcome> ExecuteTransactionConditionalAsync(string databaseKey, TransactionRequest request, IReadOnlyList<string?> expectedUpdatedAt, CancellationToken cancellationToken = default)
    {
        var observer = Volatile.Read(ref _operationObserver);
        return observer is null ? ExecuteTransactionConditionalCoreAsync(databaseKey, request, expectedUpdatedAt, cancellationToken) : Observed(observer, EngineOperation.Write, Stopwatch.GetTimestamp(), ExecuteTransactionConditionalCoreAsync(databaseKey, request, expectedUpdatedAt, cancellationToken));
    }

    public ValueTask<BulkWriteOutcome> UpdateManyAsync(string databaseKey, string collectionName, BulkUpdateRequest request, Func<int, bool>? tryReserve, CancellationToken cancellationToken)
    {
        var observer = Volatile.Read(ref _operationObserver);
        return observer is null ? UpdateManyCoreAsync(databaseKey, collectionName, request, tryReserve, cancellationToken) : Observed(observer, EngineOperation.Write, Stopwatch.GetTimestamp(), UpdateManyCoreAsync(databaseKey, collectionName, request, tryReserve, cancellationToken));
    }

    public ValueTask<BulkWriteOutcome> DeleteManyAsync(string databaseKey, string collectionName, BulkDeleteRequest request, Func<int, bool>? tryReserve, CancellationToken cancellationToken)
    {
        var observer = Volatile.Read(ref _operationObserver);
        return observer is null ? DeleteManyCoreAsync(databaseKey, collectionName, request, tryReserve, cancellationToken) : Observed(observer, EngineOperation.Write, Stopwatch.GetTimestamp(), DeleteManyCoreAsync(databaseKey, collectionName, request, tryReserve, cancellationToken));
    }

    public ValueTask<TransactionOutcome> InsertBatchUtf8Async(string databaseKey, string collectionName, IReadOnlyList<ReadOnlyMemory<byte>> payloadsUtf8, TransactionTrace? trace = null, CancellationToken cancellationToken = default)
    {
        var observer = Volatile.Read(ref _operationObserver);
        return observer is null ? InsertBatchUtf8CoreAsync(databaseKey, collectionName, payloadsUtf8, trace, cancellationToken) : Observed(observer, EngineOperation.Write, Stopwatch.GetTimestamp(), InsertBatchUtf8CoreAsync(databaseKey, collectionName, payloadsUtf8, trace, cancellationToken));
    }

    private static ValueTask<T> Observed<T>(Action<EngineOperation, long> observer, EngineOperation operation, long started, ValueTask<T> pending)
    {
        if (!pending.IsCompleted)
        {
            return ObservedSlowAsync(observer, operation, started, pending);
        }

        observer(operation, Stopwatch.GetTimestamp() - started);
        return pending;
    }

    private static async ValueTask<T> ObservedSlowAsync<T>(Action<EngineOperation, long> observer, EngineOperation operation, long started, ValueTask<T> pending)
    {
        try
        {
            return await pending.ConfigureAwait(false);
        }
        finally
        {
            observer(operation, Stopwatch.GetTimestamp() - started);
        }
    }
}
