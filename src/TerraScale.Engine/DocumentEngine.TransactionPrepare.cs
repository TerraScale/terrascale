using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private readonly record struct CreateRun(PreparedDocument[] Documents, int Failed, TransactionOutcome? Failure);

    private Dictionary<int, CreateRun> PrepareCreateRuns(CompiledSchemaCatalog catalog, IReadOnlyList<TransactionOperation> operations)
    {
        var runs = new Dictionary<int, CreateRun>();
        var nowMs = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        for (var i = 0; i < operations.Count; i++)
        {
            if (operations[i] is not { Op: TransactionOpKind.Create, Collection: { } collection } || !catalog.TryGetCollection(collection, out var compiled))
            {
                continue;
            }

            var runEnd = i + 1;
            while (runEnd < operations.Count
                && operations[runEnd] is { Op: TransactionOpKind.Create } next
                && string.Equals(next.Collection, collection, StringComparison.Ordinal))
            {
                runEnd++;
            }

            if (runEnd - i < 2 && operations is not ForkOperations)
            {
                continue;
            }

            var documents = new PreparedDocument[runEnd - i];
            for (var k = 0; k < documents.Length; k++)
            {
                if (PrepareCreate(compiled, operations[i + k], i + k, nowMs, out documents[k]) is { } failure)
                {
                    runs.Add(i, new CreateRun(documents, k, failure));
                    return runs;
                }
            }

            runs.Add(i, new CreateRun(documents, 0, null));
            i = runEnd - 1;
        }

        return runs;
    }

    private TransactionOutcome? PrepareCreate(CompiledCollection compiled, TransactionOperation create, int index, long nowMs, out PreparedDocument document)
    {
        document = default;
        if (create.Data is not { } data)
        {
            return new EngineValidationFailure($"Operation {index} (Create) requires data.");
        }

        if (create.Id is not null && !Identifiers.IsValidDocumentId(create.Id))
        {
            return new EngineValidationFailure(Identifiers.InvalidDocumentIdMessage);
        }

        if (CheckPayloadText(data) is { } badText)
        {
            return badText;
        }

        switch (DocumentCodec.PrepareForWrite(compiled, create.Id, data, isPartialUpdate: false, existingData: null, timeProvider, unixTimeMs: nowMs))
        {
            case DocumentValidationError invalid:
                return new EngineValidationFailure(invalid.Message);
            case PreparedDocument prepared when !prepared.TextValidated && CheckTypedText(compiled.Schema, data, partial: false, prepared) is { } nul:
                return nul;
            case PreparedDocument prepared:
                document = prepared;
                break;
        }

        return null;
    }
}
