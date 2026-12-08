using System.Text.Json;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed record BulkUpdateRequest(FilterNode? Where, JsonElement? Set);

public sealed record BulkDeleteRequest(FilterNode? Where);

public sealed record BulkWriteResponse(int Matched, int Affected, IReadOnlyList<string> Ids);

public readonly union BulkWriteOutcome(
    BulkWriteResponse,
    CollectionNotFound,
    EngineValidationFailure,
    UniqueConstraintFailure,
    ForeignKeyFailure,
    StorageFailure);

public sealed partial class DocumentEngine
{
    public const int MaxBulkDocuments = 1000;

    private readonly union BulkSelectOutcome(IReadOnlyList<string>, BulkWriteOutcome);

    public async ValueTask<BulkWriteOutcome> UpdateManyAsync(
        string databaseKey,
        string collectionName,
        BulkUpdateRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request?.Where is null)
        {
            return new EngineValidationFailure("Bulk update requires a 'where' filter.");
        }

        if (request.Set is not { ValueKind: JsonValueKind.Object } patch)
        {
            return new EngineValidationFailure("Bulk update requires a 'set' object.");
        }

        return await RunBulkAsync(
            databaseKey,
            collectionName,
            request.Where,
            (conn, tx, _, schema, ids, ct) => ApplyBulkUpdateAsync(conn, tx, schema, ids, patch, ct),
            cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<BulkWriteOutcome> DeleteManyAsync(
        string databaseKey,
        string collectionName,
        BulkDeleteRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request?.Where is null)
        {
            return new EngineValidationFailure("Bulk delete requires a 'where' filter.");
        }

        return await RunBulkAsync(databaseKey, collectionName, request.Where, ApplyBulkDeleteAsync, cancellationToken).ConfigureAwait(false);
    }

    private readonly record struct BulkApplied(BulkWriteOutcome Outcome, IReadOnlyList<PendingOp> Ops);

    private delegate ValueTask<BulkApplied> BulkApply(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        CollectionDefinition schema,
        IReadOnlyList<string> ids,
        CancellationToken cancellationToken);

    private async ValueTask<BulkWriteOutcome> RunBulkAsync(
        string databaseKey,
        string collectionName,
        FilterNode where,
        BulkApply apply,
        CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidName(collectionName))
        {
            return new CollectionNotFound(collectionName ?? string.Empty);
        }

        var openOutcome = await OpenExistingAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var selected = openOutcome switch
        {
            DatabaseAbsent => (BulkSelectOutcome)(BulkWriteOutcome)new CollectionNotFound(collectionName),
            SqliteConnection conn => await RunReadAsync<BulkSelectOutcome>(
                conn,
                scope => SelectBulkCandidatesAsync(scope, collectionName, where, scope.Token),
                static failure => (BulkWriteOutcome)failure,
                cancellationToken).ConfigureAwait(false),
            SqliteBusy b => (BulkWriteOutcome)StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => (BulkWriteOutcome)new StorageFailure(f.Detail),
        };

        return selected switch
        {
            BulkWriteOutcome rejected => rejected,
            IReadOnlyList<string> { Count: 0 } => new BulkWriteResponse(0, 0, []),
            IReadOnlyList<string> candidates => await ApplyBulkLockedAsync(databaseKey, collectionName, where, candidates, apply, cancellationToken).ConfigureAwait(false),
        };
    }

    private static async ValueTask<BulkSelectOutcome> SelectBulkCandidatesAsync(
        ReadScope scope,
        string collectionName,
        FilterNode where,
        CancellationToken cancellationToken)
    {
        var loaded = await LoadSchemasAsync(scope.Conn, scope.Tx, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            StorageFailure f => (BulkWriteOutcome)f,
            Dictionary<string, CollectionDefinition> schemas when schemas.TryGetValue(collectionName, out var schema) =>
                await SelectBulkIdsAsync(scope.Conn, scope.Tx, schema, schemas, where, null, cancellationToken).ConfigureAwait(false),
            Dictionary<string, CollectionDefinition> => (BulkWriteOutcome)new CollectionNotFound(collectionName),
        };
    }

    private async ValueTask<BulkWriteOutcome> ApplyBulkLockedAsync(
        string databaseKey,
        string collectionName,
        FilterNode where,
        IReadOnlyList<string> candidates,
        BulkApply apply,
        CancellationToken cancellationToken)
    {
        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var openOutcome = await OpenExistingLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            DatabaseAbsent => new CollectionNotFound(collectionName),
            SqliteConnection conn => await RunBulkOnConnectionAsync(conn, databaseKey, collectionName, where, candidates, apply, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<BulkWriteOutcome> RunBulkOnConnectionAsync(
        SqliteConnection conn,
        string databaseKey,
        string collectionName,
        FilterNode where,
        IReadOnlyList<string> candidates,
        BulkApply apply,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var loaded = await LoadSchemasAsync(conn, transaction: null, cancellationToken).ConfigureAwait(false);
            if (loaded is StorageFailure loadFailure)
            {
                return loadFailure;
            }

            if (loaded is not Dictionary<string, CollectionDefinition> schemas || !schemas.TryGetValue(collectionName, out var schema))
            {
                return new CollectionNotFound(collectionName);
            }

            var begun = SqliteAdapter.BeginImmediate(conn);
            if (begun is not SqliteTransaction opened)
            {
                return StorageFailure.BeginFailed(begun);
            }

            await using var tx = opened;
            var applied = await ApplyWithinDeadlineAsync(conn, tx, schemas, schema, where, candidates, apply, cancellationToken).ConfigureAwait(false);
            if (applied.Outcome is not BulkWriteResponse response)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return applied.Outcome;
            }

            if (applied.Ops.Count == 0)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return response;
            }

            var commit = await CommitWithOpLogAsync(conn, tx, databaseKey, applied.Ops, cancellationToken).ConfigureAwait(false);
            return commit switch
            {
                int => response,
                SqliteUniqueViolation u => new UniqueConstraintFailure(u.Detail),
                SqliteForeignKeyViolation fk => new ForeignKeyFailure(fk.Detail),
                SqliteConstraintViolation c => new EngineValidationFailure(c.Detail),
                SqliteBusy b => StorageFailure.Busy(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
    }

    private async ValueTask<BulkApplied> ApplyWithinDeadlineAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        CollectionDefinition schema,
        FilterNode where,
        IReadOnlyList<string> candidates,
        BulkApply apply,
        CancellationToken cancellationToken)
    {
        using var deadline = SqliteAdapter.StartDeadline(conn, timeProvider, cancellationToken);
        try
        {
            var rechecked = await SelectBulkIdsAsync(conn, tx, schema, schemas, where, candidates, deadline.Token).ConfigureAwait(false);
            var applied = rechecked switch
            {
                BulkWriteOutcome rejected => new BulkApplied(rejected, []),
                IReadOnlyList<string> { Count: 0 } => new BulkApplied(new BulkWriteResponse(0, 0, []), []),
                IReadOnlyList<string> ids => await apply(conn, tx, schemas, schema, ids, deadline.Token).ConfigureAwait(false),
            };
            return deadline.Expired ? new BulkApplied(StorageFailure.TimedOut(deadline.Budget), []) : applied;
        }
        catch (OperationCanceledException) when (deadline.Expired && !cancellationToken.IsCancellationRequested)
        {
            return new BulkApplied(StorageFailure.TimedOut(deadline.Budget), []);
        }
    }

    private static async ValueTask<BulkSelectOutcome> SelectBulkIdsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        Dictionary<string, CollectionDefinition> schemas,
        FilterNode where,
        IReadOnlyList<string>? candidates,
        CancellationToken cancellationToken)
    {
        var compiled = QueryCompiler.CompileWhere(schema, where, schemas, "t0");
        if (compiled is not CompiledWhere clause)
        {
            return compiled switch
            {
                QueryCompileError compileError => (BulkWriteOutcome)new EngineValidationFailure(compileError.Message),
                CompiledWhere => (BulkWriteOutcome)new StorageFailure("Filter compilation ended in an inconsistent state."),
            };
        }

        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        List<(string Name, object? Value)> parameters = [.. clause.Parameters, ("@bulkLimit", MaxBulkDocuments + 1)];
        var restrict = string.Empty;
        if (candidates is not null)
        {
            parameters.Add(("@bulkIds", JsonSerializer.Serialize(candidates, EngineJson.Options)));
            restrict = "t0.id IN (SELECT value FROM json_each(@bulkIds)) AND ";
        }

        var rows = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            $"SELECT t0.id FROM {table} t0 WHERE {restrict}({clause.Sql}) ORDER BY t0.id ASC LIMIT @bulkLimit;",
            parameters,
            static reader => reader.GetString(0),
            cancellationToken).ConfigureAwait(false);
        return rows switch
        {
            IReadOnlyList<string> ids when ids.Count > MaxBulkDocuments =>
                (BulkWriteOutcome)new EngineValidationFailure($"The filter matches more than {MaxBulkDocuments} documents; narrow it and repeat."),
            IReadOnlyList<string> ids => (BulkSelectOutcome)ids,
            SqliteBusy b => (BulkWriteOutcome)StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => (BulkWriteOutcome)new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<BulkApplied> ApplyBulkUpdateAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        IReadOnlyList<string> ids,
        JsonElement patch,
        CancellationToken cancellationToken)
    {
        var pending = new List<PendingOp>(ids.Count);
        var written = new List<string>(ids.Count);
        for (var i = 0; i < ids.Count; i++)
        {
            var outcome = await UpdateInTransactionAsync(conn, tx, schema, ids[i], patch, partial: true, cancellationToken).ConfigureAwait(false);
            switch (outcome)
            {
                case StoredDocument doc:
                    BulkApplied? refused = DocumentWriteOp(OpLogKinds.DocumentUpdate, schema.Name, doc) switch
                    {
                        PendingOp op => KeepBulkWrite(pending, written, op, doc.Id),
                        EngineValidationFailure tooLarge => new BulkApplied(new EngineValidationFailure($"Document '{ids[i]}': {tooLarge.Message}"), []),
                    };
                    if (refused is { } stop)
                    {
                        return stop;
                    }

                    break;
                case DocumentNotFound:
                    break;
                case CollectionNotFound nf:
                    return new BulkApplied(nf, []);
                case EngineValidationFailure v:
                    return new BulkApplied(new EngineValidationFailure($"Document '{ids[i]}': {v.Message}"), []);
                case UniqueConstraintFailure u:
                    return new BulkApplied(u, []);
                case ForeignKeyFailure fk:
                    return new BulkApplied(fk, []);
                case StorageFailure f:
                    return new BulkApplied(f, []);
            }
        }

        return new BulkApplied(new BulkWriteResponse(ids.Count, written.Count, written), pending);
    }

    private static BulkApplied? KeepBulkWrite(List<PendingOp> pending, List<string> written, PendingOp op, string id)
    {
        pending.Add(op);
        written.Add(id);
        return null;
    }

    private async ValueTask<BulkApplied> ApplyBulkDeleteAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        CollectionDefinition schema,
        IReadOnlyList<string> ids,
        CancellationToken cancellationToken)
    {
        var pending = new List<PendingOp>(ids.Count);
        var deleted = new List<string>(ids.Count);
        for (var i = 0; i < ids.Count; i++)
        {
            var deleteHlc = Clock.Next();
            var outcome = await DeleteInTransactionAsync(conn, tx, schemas, schema, ids[i], deleteHlc, cancellationToken).ConfigureAwait(false);
            switch (outcome)
            {
                case DocumentDeleted done:
                    pending.Add(DocumentDeleteOp(schema.Name, done.Id, deleteHlc));
                    deleted.Add(done.Id);
                    break;
                case DocumentNotFound:
                    break;
                case CollectionNotFound nf:
                    return new BulkApplied(nf, []);
                case ForeignKeyFailure fk:
                    return new BulkApplied(fk, []);
                case StorageFailure f:
                    return new BulkApplied(f, []);
            }
        }

        return new BulkApplied(new BulkWriteResponse(ids.Count, deleted.Count, deleted), pending);
    }
}
