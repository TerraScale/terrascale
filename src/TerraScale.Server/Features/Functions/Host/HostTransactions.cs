using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Functions.Runtime;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Functions.Host;

public sealed class HostTransaction(string id, ResolvedDatabase database)
{
    public const int MaxWrites = DocumentEngine.MaxTransactionOperations;
    public const long MaxBytes = 4L * 1024 * 1024;

    public string Id { get; } = id;

    public ResolvedDatabase Database { get; } = database;

    public Lock Gate { get; } = new();

    public Dictionary<(string Collection, string Id), string?> Reads { get; } = [];

    public List<(string Collection, QueryRequest Query, string Fingerprint)> Queries { get; } = [];

    public List<HostWrite> Writes { get; } = [];

    public long Bytes { get; set; }
}

public sealed partial class FunctionHost
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> CommitGates = new(StringComparer.Ordinal);

    private static string Version(StoredDocument document) => document.UpdatedAt.ToString("O", CultureInfo.InvariantCulture);

    private async ValueTask<HostCallResult> BeginAsync(JsonElement request, CancellationToken cancellationToken)
    {
        var resolved = await ResolveAsync(request, true, cancellationToken);
        if (resolved is not ResolvedDatabase db)
        {
            return HostCallRefusal.Of(resolved);
        }

        if (context.Transactions.Count >= 16)
        {
            return HostAnswers.Invalid("At most 16 transactions can be open in one invocation.");
        }

        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
        context.Transactions[id] = new HostTransaction(id, db);
        return HostAnswers.Write(writer =>
        {
            writer.WriteString("kind", "value");
            writer.WriteStartObject("value");
            writer.WriteString("transaction", id);
            writer.WriteEndObject();
        });
    }

    private HostTransaction? Transaction(JsonElement request) =>
        Text(request, "transaction") is { } id && context.Transactions.TryGetValue(id, out var transaction) ? transaction : null;

    private async ValueTask<HostCallResult> TxGetAsync(JsonElement request, CancellationToken cancellationToken)
    {
        if (Transaction(request) is not { } tx)
        {
            return HostAnswers.Invalid("The transaction is not open.");
        }

        var id = Text(request, "id");
        if (!CollectionName(request, out var collection) || id is null || !Identifiers.IsValidDocumentId(id))
        {
            return HostAnswers.Invalid("tx.get needs a collection and a valid document id.");
        }

        var watch = Stopwatch.StartNew();
        var outcome = await services.Engine.GetDocumentAsync(tx.Database.EngineKey, collection, id, cancellationToken: cancellationToken);
        Meter(tx.Database.Name, EndpointGroups.Transactions, watch, 0, 0, 1, 0);
        StoredDocument? stored;
        switch (outcome)
        {
            case StoredDocument document:
                stored = document;
                break;
            case DocumentNotFound:
                stored = null;
                break;
            case CollectionNotFound missing:
                return HostAnswers.Engine(missing);
            case EngineValidationFailure invalid:
                return HostAnswers.Engine(invalid);
            case StorageFailure failure:
                return HostAnswers.Engine(failure);
            default:
                return HostAnswers.Unavailable("The database did not answer.");
        }

        lock (tx.Gate)
        {
            _ = tx.Reads.TryAdd((collection, id), stored is null ? null : Version(stored));
            stored = Overlay(tx, collection, id, stored);
        }

        return stored is null ? HostAnswers.NotFound() : HostAnswers.Document(stored);
    }

    private StoredDocument? Overlay(HostTransaction tx, string collection, string id, StoredDocument? stored)
    {
        foreach (var write in tx.Writes.Where(write => write.Collection == collection && write.Id == id))
        {
            var now = services.Time.GetUtcNow();
            stored = write.Op switch
            {
                "delete" => null,
                "insert" or "upsert" => new StoredDocument(id, stored?.CreatedAt ?? now, now, Fields(write.Data)),
                _ when stored is null => null,
                _ => stored with { UpdatedAt = now, Data = Merge(stored.Data, Fields(write.Data)) },
            };
        }

        return stored;
    }

    private static Dictionary<string, JsonElement> Fields(JsonElement? data) =>
        data is { ValueKind: JsonValueKind.Object } body
            ? body.EnumerateObject().Where(static property => property.Name != "id").ToDictionary(static property => property.Name, static property => property.Value.Clone(), StringComparer.Ordinal)
            : new Dictionary<string, JsonElement>(StringComparer.Ordinal);

    private static Dictionary<string, JsonElement> Merge(IReadOnlyDictionary<string, JsonElement> current, Dictionary<string, JsonElement> patch)
    {
        var merged = new Dictionary<string, JsonElement>(current, StringComparer.Ordinal);
        foreach (var (key, value) in patch)
        {
            merged[key] = value;
        }

        return merged;
    }

    private async ValueTask<HostCallResult> TxQueryAsync(JsonElement request, CancellationToken cancellationToken)
    {
        if (Transaction(request) is not { } tx)
        {
            return HostAnswers.Invalid("The transaction is not open.");
        }

        if (!CollectionName(request, out var collection) || Parse<QueryRequest>(request, "query", "{}") is not { } query)
        {
            return HostAnswers.Invalid("tx.query needs a collection and a query object.");
        }

        var watch = Stopwatch.StartNew();
        var outcome = await services.Engine.QueryAsync(tx.Database.EngineKey, collection, query, cancellationToken);
        switch (outcome)
        {
            case QueryResponse page:
                Meter(tx.Database.Name, EndpointGroups.Transactions, watch, 0, 0, page.Items.Count, 0);
                lock (tx.Gate)
                {
                    tx.Queries.Add((collection, query, Fingerprint(page)));
                }

                return HostAnswers.Documents(page);
            case CollectionNotFound missing:
                return HostAnswers.Engine(missing);
            case EngineValidationFailure invalid:
                return HostAnswers.Engine(invalid);
            case StorageFailure failure:
                return HostAnswers.Engine(failure);
        }

        return HostAnswers.Unavailable("The database did not answer.");
    }

    private static string Fingerprint(QueryResponse page)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var item in page.Items)
        {
            hash.AppendData(System.Text.Encoding.UTF8.GetBytes(item.Id + "\n" + Version(item) + "\n"));
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private HostCallResult TxWrite(JsonElement request)
    {
        if (Transaction(request) is not { } tx)
        {
            return HostAnswers.Invalid("The transaction is not open.");
        }

        if (ReadWrite(request) is not { } write)
        {
            return HostAnswers.Invalid("tx.write needs a write object with op, collection, id and data.");
        }

        var size = write.Data?.GetRawText().Length ?? 0;
        lock (tx.Gate)
        {
            if (tx.Writes.Count >= HostTransaction.MaxWrites)
            {
                return HostAnswers.Invalid($"A transaction holds at most {HostTransaction.MaxWrites} writes.");
            }

            if (tx.Bytes + size > HostTransaction.MaxBytes)
            {
                return HostAnswers.Invalid("A transaction holds at most 4 MiB of writes.");
            }

            var id = write.Id ?? Ulid.NewUlid(services.Time.GetUtcNow()).ToString();
            tx.Writes.Add(write with { Id = id });
            tx.Bytes += size;
            return HostAnswers.Write(writer =>
            {
                writer.WriteString("kind", "ok");
                writer.WriteStartObject("value");
                writer.WriteString("id", id);
                writer.WriteEndObject();
            });
        }
    }

    private HostCallResult Abort(JsonElement request)
    {
        if (Text(request, "transaction") is { } id)
        {
            _ = context.Transactions.TryRemove(id, out _);
        }

        return HostAnswers.Ok();
    }

    private async ValueTask<HostCallResult> CommitAsync(JsonElement request, CancellationToken cancellationToken)
    {
        if (Text(request, "transaction") is not { } id || !context.Transactions.TryRemove(id, out var tx))
        {
            return HostAnswers.Invalid("The transaction is not open.");
        }

        if (tx.Writes.Count == 0)
        {
            return await ValidateReadsAsync(tx, cancellationToken) ?? HostAnswers.Committed();
        }

        if (context.DryRun)
        {
            context.Discarded();
            return await ValidateReadsAsync(tx, cancellationToken) ?? HostAnswers.Committed();
        }

        var gate = CommitGates.GetOrAdd(tx.Database.EngineKey, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (await ValidateReadsAsync(tx, cancellationToken) is { } conflict)
            {
                return conflict;
            }

            var operations = new List<TransactionOperation>(tx.Writes.Count);
            var expected = new List<string?>(tx.Writes.Count);
            foreach (var write in tx.Writes)
            {
                operations.Add(new TransactionOperation(
                    write.Op switch
                    {
                        "insert" => TransactionOpKind.Create,
                        "update" => TransactionOpKind.Update,
                        "upsert" => TransactionOpKind.Upsert,
                        _ => TransactionOpKind.Delete,
                    },
                    write.Collection,
                    write.Id,
                    write.Data));
                expected.Add(write.ExpectedVersion ?? (write.Op != "insert" && tx.Reads.TryGetValue((write.Collection, write.Id!), out var read) ? read : null));
            }

            var watch = Stopwatch.StartNew();
            var outcome = await services.Engine.ExecuteTransactionConditionalAsync(tx.Database.EngineKey, new TransactionRequest(operations), expected, cancellationToken);
            Meter(tx.Database.Name, EndpointGroups.Transactions, watch, tx.Bytes, 0, 0, operations.Count);
            return outcome switch
            {
                TransactionResponse => HostAnswers.Committed(),
                PreconditionFailed => HostAnswers.Conflict("A document changed after this transaction read it."),
                UniqueConstraintFailure => HostAnswers.Conflict("A unique field already holds a value this transaction writes."),
                DocumentNotFound missing => HostAnswers.Conflict($"The document {missing.Id} in {missing.Collection} no longer exists."),
                CollectionNotFound missing => HostAnswers.Engine(missing),
                EngineValidationFailure invalid => HostAnswers.Engine(invalid),
                ForeignKeyFailure foreign => HostAnswers.Engine(foreign),
                StorageFailure failure => HostAnswers.Engine(failure),
            };
        }
        finally
        {
            gate.Release();
        }
    }

    private async ValueTask<string> CurrentVersionAsync(HostTransaction tx, string collection, string id, CancellationToken cancellationToken) =>
        await services.Engine.GetDocumentAsync(tx.Database.EngineKey, collection, id, cancellationToken: cancellationToken) switch
        {
            StoredDocument document => Version(document),
            DocumentNotFound or CollectionNotFound => string.Empty,
            EngineValidationFailure => "invalid",
            StorageFailure => "unavailable",
        };

    private async ValueTask<HostCallResult?> ValidateReadsAsync(HostTransaction tx, CancellationToken cancellationToken)
    {
        var written = tx.Writes.Select(static write => (write.Collection, write.Id!)).ToHashSet();
        foreach (var ((collection, id), version) in tx.Reads)
        {
            if (written.Contains((collection, id)) && version is not null)
            {
                continue;
            }

            var current = await CurrentVersionAsync(tx, collection, id, cancellationToken);
            if (current == "unavailable")
            {
                return HostAnswers.Unavailable("The database could not check this transaction's reads right now.");
            }

            if (!string.Equals(current.Length == 0 ? null : current, version, StringComparison.Ordinal))
            {
                return HostAnswers.Conflict($"The document {id} in {collection} changed after this transaction read it.");
            }
        }

        foreach (var (collection, query, fingerprint) in tx.Queries)
        {
            var outcome = await services.Engine.QueryAsync(tx.Database.EngineKey, collection, query, cancellationToken);
            if (outcome is not QueryResponse page)
            {
                return HostAnswers.Unavailable("The database could not check this transaction's queries right now.");
            }

            if (!string.Equals(Fingerprint(page), fingerprint, StringComparison.Ordinal))
            {
                return HostAnswers.Conflict($"The results of a query on {collection} changed after this transaction read them.");
            }
        }

        return null;
    }
}
