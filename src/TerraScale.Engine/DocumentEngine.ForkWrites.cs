using System.Text.Json;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private sealed class ForkOperations(IReadOnlyList<StoredDocument> rows) : List<TransactionOperation>(rows.Count)
    {
        internal IReadOnlyList<StoredDocument> Source { get; } = rows;
    }

    private async ValueTask<bool> WriteForkPageAsync(string destinationKey, string collection, IReadOnlyList<StoredDocument> rows, CancellationToken ct)
    {
        var operations = new ForkOperations(rows);
        var latest = DateTimeOffset.MinValue;
        foreach (var row in rows)
        {
            var data = row.Data is RawJsonDocumentData rawData
                ? JsonElement.Parse(rawData.Utf8Json)
                : JsonSerializer.SerializeToElement(row.Data, EngineJson.Options);
            operations.Add(new TransactionOperation(TransactionOpKind.Create, collection, row.Id, data));
            if (row.UpdatedAt > latest)
            {
                latest = row.UpdatedAt;
            }
        }

        ObserveWriteTimestamp(destinationKey, latest);
        return await ExecuteTransactionAsync(destinationKey, new TransactionRequest(operations, ReturnDocuments: false), ct).ConfigureAwait(false) is TransactionResponse;
    }

    private TransactionOutcome? InsertForkRows(
        sqlite3 db, RawHandleState? state, CompiledCollection compiled, PreparedDocument[] prepared, ForkOperations fork,
        TransactionResults results, List<PendingOp> pendingOps, DateTimeOffset now, ReadOnlySpan<byte> nowUtf8, CancellationToken ct)
    {
        var firstHlc = Clock.NextBatch(fork.Count, now.ToUnixTimeMilliseconds());
        for (var i = 0; i < fork.Count; i++)
        {
            var inserted = ExecuteInsertPreparedRaw(db, state, compiled, prepared[i], now, nowUtf8, out _, out _, ct, fork.Source[i]);
            if (RecordWrite(results, pendingOps, OpLogKinds.DocumentInsert, fork[i], inserted, firstHlc + i) is { } failure)
            {
                return failure;
            }
        }

        return null;
    }
}
