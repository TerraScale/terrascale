using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private static EngineValidationFailure? ReadTransactionGuards(TransactionRequest request, TransactionTrace trace)
    {
        var operations = request.Operations;
        if (operations is null || operations.Count > MaxTransactionOperations)
        {
            return null;
        }

        DateTimeOffset?[]? guards = null;
        for (var i = 0; i < operations.Count; i++)
        {
            if (operations[i] is not { } op || (op.IfUpdatedAt is null && op.Op != TransactionOpKind.Check))
            {
                continue;
            }

            trace.Reach(i);
            if (op.Op is TransactionOpKind.Create or TransactionOpKind.Enqueue or TransactionOpKind.Ack or TransactionOpKind.Publish)
            {
                return new EngineValidationFailure($"{op.Op} does not accept ifUpdatedAt.");
            }

            if (op.Op == TransactionOpKind.Check && op is not { IfUpdatedAt: not null, Data: null })
            {
                return new EngineValidationFailure("Check requires id and ifUpdatedAt, and accepts no data.");
            }

            if (op.Id is not { } id || !Identifiers.IsValidDocumentId(id))
            {
                return new EngineValidationFailure(Identifiers.InvalidDocumentIdMessage);
            }

            if (ParseExpectedVersion(op.IfUpdatedAt!) is not DateTimeOffset at)
            {
                return new EngineValidationFailure("ifUpdatedAt must be the document's ISO-8601 updatedAt value.");
            }

            (guards ??= new DateTimeOffset?[operations.Count])[i] = at;
        }

        trace.Leave();
        trace.Guards = guards;
        return null;
    }

    private static TransactionOutcome? RecordCheck(List<TransactionResultItem> results, TransactionOperation op, TransactionTrace? trace)
    {
        if (trace?.Guards is null)
        {
            return new StorageFailure("Precondition check ended in an inconsistent state.");
        }

        results.Add(new TransactionResultItem(TransactionOpKind.Check, op.Collection, op.Id!, null));
        return null;
    }

    private static TransactionOutcome RefuseUnmetGuard(TransactionTrace? trace, PreconditionFailed unmet)
    {
        if (trace is null)
        {
            return new StorageFailure("Precondition check ended in an inconsistent state.");
        }

        trace.Unmet = unmet;
        return new EngineValidationFailure($"Document '{unmet.Id}' in '{unmet.Collection}' was modified.");
    }

    private TransactionOutcome? CheckGuardsRaw(
        sqlite3 db, RawHandleState? state, string databaseKey, IReadOnlyList<TransactionOperation> operations,
        CompiledSchemaCatalog catalog, IReadOnlyList<DateTimeOffset?> guards, TransactionTrace trace, CancellationToken cancellationToken)
    {
        for (var i = 0; i < guards.Count; i++)
        {
            if (guards[i] is not { } want)
            {
                continue;
            }

            trace.Reach(i);
            if (!catalog.TryGetCollection(operations[i].Collection, out var compiled))
            {
                return new CollectionNotFound(operations[i].Collection);
            }

            var fetched = FetchVersionAndRowidRaw(db, state, compiled, operations[i].Id!, cancellationToken);
            if (fetched is not VersionAndRowid current)
            {
                return fetched switch
                {
                    DocumentNotFound missing => missing,
                    StorageFailure failure => failure,
                    VersionAndRowid => new StorageFailure("Precondition check ended in an inconsistent state."),
                };
            }

            ObserveWriteTimestamp(databaseKey, current.UpdatedAt);
            if (!MatchesUpdatedAt(current.UpdatedAt, want))
            {
                return RefuseUnmetGuard(trace, new PreconditionFailed(compiled.Schema.Name, operations[i].Id!, current.UpdatedAt));
            }
        }

        return null;
    }
}
