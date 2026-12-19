using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.Hosting;

public sealed partial class AppDocumentStore
{
    public const int MaxWrites = 25;

    private static readonly HostingError ReadOnly = new(403, "database_read_only", "This release has no database write access.");
    private static readonly HostingError InvalidWrite = HostingError.Invalid("Supply a valid document mutation and version.");
    private static readonly HostingError InvalidBatch = HostingError.Invalid(
        "Supply 1 to 25 valid document mutations with versions, each document at most once.");
    private static readonly HostingError TooLargeWrite = HostingError.Invalid("Application document writes are limited to 64 KiB.");
    private static readonly HostingError Mismatch = HostingError.Invalid("The document does not match the collection.");

    private static bool IsValid(AppWrite? write) =>
        write is not null && Identifiers.IsValidName(write.Collection) && Identifiers.IsValidDocumentId(write.Id)
        && write.Op is "insert" or "replace" or "update" or "delete"
        && (write.Op == "insert" ? write.Expected is null : write.Expected is { Length: > 0 and <= 40 })
        && (write.Op == "delete" ? write.Data is null : write.Data is { ValueKind: JsonValueKind.Object });

    private static int Size(JsonElement? data) =>
        data is { } value ? JsonSerializer.SerializeToUtf8Bytes(value, HostingJson.Options).Length : 0;

    private static int Size(IReadOnlyDictionary<string, JsonElement> data) =>
        JsonSerializer.SerializeToUtf8Bytes(data, HostingJson.Options).Length;

    private static long Growth(AppWrite write, int size, IReadOnlyDictionary<string, JsonElement>? previous)
    {
        if (previous is null)
        {
            return size;
        }
        if (write.Op == "delete")
        {
            return -Size(previous);
        }
        if (write.Op == "replace")
        {
            return size - Size(previous);
        }
        var merged = new Dictionary<string, JsonElement>(previous, StringComparer.Ordinal);
        foreach (var property in write.Data!.Value.EnumerateObject())
        {
            merged[property.Name] = property.Value;
        }
        return Size(merged) - Size(previous);
    }

    private ValueTask<AppLocationResult> WritableAsync(AppKey key, AppDatabase? database, string userId, CancellationToken ct) =>
        database is null || database.ReadOnly
            ? ValueTask.FromResult<AppLocationResult>(ReadOnly)
            : LocateAsync(key, database, userId, true, ct);

    internal async ValueTask<HostingResult> WriteAsync(
        AppKey key, AppDatabase? database, string userId, AppWrite write, bool bypassQuota, CancellationToken ct)
    {
        if (database is null || database.ReadOnly)
        {
            return ReadOnly;
        }
        if (!IsValid(write))
        {
            return InvalidWrite;
        }
        if (Size(write.Data) > HostingLimits.MaxRequestBytes)
        {
            return TooLargeWrite;
        }
        return await WritableAsync(key, database, userId, ct) switch
        {
            AppDatabaseLocation location => await MutateAsync(key, location.EngineKey, write, bypassQuota, ct),
            HostingError error => error,
        };
    }

    internal async ValueTask<HostingResult> WriteManyAsync(
        AppKey key, AppDatabase? database, string userId, IReadOnlyList<AppWrite> writes, bool bypassQuota, CancellationToken ct)
    {
        if (database is null || database.ReadOnly)
        {
            return ReadOnly;
        }
        if (writes is not { Count: > 0 and <= MaxWrites } || !writes.All(IsValid)
            || writes.Select(x => (x.Collection, x.Id)).Distinct().Count() != writes.Count)
        {
            return InvalidBatch;
        }
        var sizes = writes.Select(x => Size(x.Data)).ToArray();
        if (sizes.Sum() > HostingLimits.MaxRequestBytes)
        {
            return TooLargeWrite;
        }
        if (writes.Count == 1)
        {
            return await WriteAsync(key, database, userId, writes[0], bypassQuota, ct);
        }
        return await WritableAsync(key, database, userId, ct) switch
        {
            AppDatabaseLocation location => await CommitManyAsync(key, location.EngineKey, writes, sizes, bypassQuota, ct),
            HostingError error => error,
        };
    }

    private async ValueTask<HostingResult> CommitManyAsync(
        AppKey key, string db, IReadOnlyList<AppWrite> writes, int[] sizes, bool bypassQuota, CancellationToken ct)
    {
        var growth = 0L;
        for (var i = 0; i < writes.Count; i++)
        {
            var write = writes[i];
            if (write.Op == "insert")
            {
                growth += sizes[i];
                continue;
            }
            var current = await CurrentAsync(db, write, ct);
            if (current is not StoredDocument previous)
            {
                return current is HostingError error ? error : HostingError.Storage();
            }
            growth += Growth(write, sizes[i], previous.Data);
        }
        if (await EnsureCollectionsAsync(db, writes.Where(x => x.Op == "insert").Select(x => x.Collection), ct) is { } failed)
        {
            return failed;
        }
        var operations = writes.Select(x => new TransactionOperation(x.Op switch
        {
            "insert" => TransactionOpKind.Create,
            "replace" => TransactionOpKind.Upsert,
            "update" => TransactionOpKind.Update,
            _ => TransactionOpKind.Delete,
        }, x.Collection, x.Id, x.Data)).ToArray();
        async ValueTask<HostingResult> execute(CancellationToken token) =>
            await engine.ExecuteTransactionConditionalAsync(db, new TransactionRequest(operations), writes.Select(x => x.Expected).ToArray(), token) switch
            {
                TransactionResponse => new HostingSuccess(),
                DocumentNotFound or PreconditionFailed or UniqueConstraintFailure or ForeignKeyFailure => HostingError.DataConflict(),
                CollectionNotFound => Missing,
                EngineValidationFailure => Mismatch,
                StorageFailure => HostingError.Storage(),
            };
        return bypassQuota
            ? await execute(ct)
            : await quota.WriteAsync(key, growth, execute, ct);
    }

    private readonly union CurrentResult(StoredDocument, HostingError);

    private async ValueTask<CurrentResult> CurrentAsync(string db, AppWrite write, CancellationToken ct) =>
        await engine.GetDocumentAsync(db, write.Collection, write.Id, cancellationToken: ct) switch
        {
            StoredDocument previous when Version(previous) == write.Expected => previous,
            StoredDocument or DocumentNotFound => HostingError.DataConflict(),
            CollectionNotFound => Missing,
            EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };

    private async ValueTask<HostingError?> EnsureCollectionsAsync(string db, IEnumerable<string> collections, CancellationToken ct)
    {
        if (hosting.LinkProjects)
        {
            return null;
        }
        foreach (var table in collections.Distinct(StringComparer.Ordinal))
        {
            var ready = await engine.CreateCollectionAsync(db, new CreateCollectionRequest(table), ct) switch
            {
                CollectionAlreadyExists or CollectionDefinition => true,
                EngineValidationFailure or StorageFailure => false,
            };
            if (!ready)
            {
                return HostingError.Storage();
            }
        }
        return null;
    }

    private async ValueTask<HostingResult> MutateAsync(AppKey key, string db, AppWrite write, bool bypassQuota, CancellationToken ct)
    {
        var table = write.Collection;
        if (write.Op == "delete")
        {
            return await engine.DeleteDocumentConditionalAsync(db, table, write.Id, write.Expected, ct) switch
            {
                DocumentDeleted => new HostingSuccess(),
                PreconditionFailed or DocumentNotFound or ForeignKeyFailure => HostingError.DataConflict(),
                CollectionNotFound => Missing,
                EngineValidationFailure => HostingError.Invalid("Invalid document version."),
                StorageFailure => HostingError.Storage(),
            };
        }

        var data = write.Data!.Value;
        var size = Size(data);
        if (write.Op is "replace" or "update")
        {
            return await CurrentAsync(db, write, ct) switch
            {
                StoredDocument previous => bypassQuota
                    ? await UpdateAsync(db, write, data, ct)
                    : await quota.WriteAsync(key, Growth(write, size, previous.Data),
                        token => UpdateAsync(db, write, data, token), ct),
                HostingError error => error,
            };
        }

        if (await EnsureCollectionsAsync(db, [table], ct) is { } failed)
        {
            return failed;
        }
        async ValueTask<HostingResult> insert(CancellationToken token) =>
            await engine.InsertDocumentAsync(db, table, data, write.Id, token) switch
            {
                StoredDocument => new HostingSuccess(),
                DocumentNotFound or UniqueConstraintFailure or ForeignKeyFailure => HostingError.DataConflict(),
                CollectionNotFound => Missing,
                EngineValidationFailure => Mismatch,
                StorageFailure => HostingError.Storage(),
            };
        return bypassQuota
            ? await insert(ct)
            : await quota.WriteAsync(key, size, insert, ct);
    }

    private async ValueTask<HostingResult> UpdateAsync(string db, AppWrite write, JsonElement data, CancellationToken ct) =>
        await engine.UpdateDocumentConditionalAsync(db, write.Collection, write.Id, data, write.Op == "update", write.Expected, ct) switch
        {
            StoredDocument => new HostingSuccess(),
            DocumentNotFound or PreconditionFailed or UniqueConstraintFailure or ForeignKeyFailure => HostingError.DataConflict(),
            CollectionNotFound => Missing,
            EngineValidationFailure => Mismatch,
            StorageFailure => HostingError.Storage(),
        };
}
