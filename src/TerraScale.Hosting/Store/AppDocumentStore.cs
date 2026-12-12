using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.Hosting;

public sealed record AppDatabaseLocation(string Id, string EngineKey, IReadOnlyList<string>? Regions = null);
public readonly union AppLocationResult(AppDatabaseLocation, HostingError);
public delegate ValueTask<AppLocationResult> ResolveAppDatabase(AppKey key, string name, CancellationToken ct);
public sealed record AppQuery(string Collection, string? Field = null, string? Value = null,
    int Limit = 20, int Offset = 0, string? Id = null);
public sealed record AppWrite(string Op, string Collection, string Id, JsonElement? Data = null, string? Expected = null);
public sealed record AppDocument(string Id, string UpdatedAt, IReadOnlyDictionary<string, JsonElement> Data);
public sealed record AppDocuments(string Collection, IReadOnlyList<AppDocument> Rows, bool HasMore);
public sealed record AppRead(AppDocuments Documents, string DatabaseKey);
public readonly union AppReadResult(AppRead, HostingError);
internal readonly record struct AppWritten(string DatabaseKey);
internal readonly union AppWriteResult(AppWritten, HostingError);

public sealed class AppDocumentStore(DocumentEngine engine, HostingDatabase hosting, AppQuota quota, ResolveAppDatabase? resolve = null)
{
    private static readonly HostingError Unavailable = new(409, "database_unavailable", "The release needs its original project database.");
    private static readonly HostingError Missing = new(404, "collection_not_found", "Create the collection in the connected database first.");

    public ValueTask<AppLocationResult> ResolveAsync(AppKey key, string name, CancellationToken ct)
    {
        if (!Identifiers.IsValidName(name))
        {
            return ValueTask.FromResult<AppLocationResult>(HostingError.Invalid("Use a valid project database name."));
        }
        if (resolve is not null)
        {
            return resolve(key, name, ct);
        }
        return hosting.LinkProjects
            ? ValueTask.FromResult<AppLocationResult>(Unavailable)
            : ValueTask.FromResult<AppLocationResult>(new AppDatabaseLocation(name, $"local_{key.Id}_{name}"));
    }

    internal async ValueTask<AppReadResult> ReadAsync(AppKey key, AppDatabase? database, AppQuery query, CancellationToken ct)
    {
        if (database is null)
        {
            return Unavailable;
        }
        if (!Identifiers.IsValidName(query.Collection) || query.Limit is < 1 or > 50 || query.Offset is < 0 or > 100000
            || (query.Field is null) != (query.Value is null) || query.Value?.Length > 512
            || query.Field is not null && !Identifiers.IsValidFieldPath(query.Field)
            || query.Id is not null && (!Identifiers.IsValidDocumentId(query.Id) || query.Field is not null || query.Offset != 0))
        {
            return HostingError.Invalid("Use a valid document id or a page of 1 to 50 documents.");
        }
        return await ResolveAsync(key, database.Name, ct) switch
        {
            AppDatabaseLocation location when location.Id == database.Id => await ReadPageAsync(location.EngineKey, query, ct),
            AppDatabaseLocation => Unavailable,
            HostingError error => error,
        };
    }

    private async ValueTask<AppReadResult> ReadPageAsync(string db, AppQuery query, CancellationToken ct)
    {
        if (query.Id is { } id)
        {
            return await engine.GetDocumentAsync(db, query.Collection, id, cancellationToken: ct) switch
            {
                StoredDocument item => Page(db, query, [item]),
                DocumentNotFound => Page(db, query, []),
                CollectionNotFound => hosting.LinkProjects ? Missing : Page(db, query, []),
                EngineValidationFailure => HostingError.Invalid("Invalid document lookup."),
                StorageFailure => HostingError.Storage(),
            };
        }

        var where = query.Field is null ? null :
            new FilterNode(FilterOperator.Eq, query.Field, JsonSerializer.SerializeToElement(query.Value, HostingJson.Options));
        var request = new QueryRequest(Where: where, Sort: [new SortSpec("id")], Limit: query.Limit + 1,
            Offset: query.Offset, IncludeTotal: false);
        return await engine.QueryAsync(db, query.Collection, request, ct) switch
        {
            QueryResponse page => Page(db, query, page.Items),
            CollectionNotFound => hosting.LinkProjects ? Missing : Page(db, query, []),
            EngineValidationFailure => HostingError.Invalid("Invalid document query."),
            StorageFailure => HostingError.Storage(),
        };
    }

    private static AppReadResult Page(string db, AppQuery query, IReadOnlyList<StoredDocument> items)
    {
        var rows = items.Take(query.Limit).Select(x => new AppDocument(
            x.Id, x.UpdatedAt.ToString("O", CultureInfo.InvariantCulture), x.Data)).ToArray();
        var documents = new AppDocuments(query.Collection, rows, items.Count > rows.Length);
        return JsonSerializer.SerializeToUtf8Bytes(documents, HostingJson.Options).Length > HostingLimits.MaxStateBytes
            ? HostingError.Invalid("Use a smaller document page. A result may contain up to 128 KiB.")
            : new AppRead(documents, db);
    }

    internal async ValueTask<AppWriteResult> WriteAsync(AppKey key, AppDatabase? database, AppWrite write, CancellationToken ct)
    {
        if (database is null || database.ReadOnly)
        {
            return new HostingError(403, "database_read_only", "This release has no database write access.");
        }
        if (!Identifiers.IsValidName(write.Collection) || !Identifiers.IsValidDocumentId(write.Id)
            || write.Op is not ("insert" or "replace" or "delete")
            || (write.Op == "insert" ? write.Expected is not null : write.Expected is not { Length: > 0 and <= 40 })
            || (write.Op == "delete" ? write.Data is not null : write.Data is not { ValueKind: JsonValueKind.Object }))
        {
            return HostingError.Invalid("Supply a valid document mutation and version.");
        }
        return await ResolveAsync(key, database.Name, ct) switch
        {
            AppDatabaseLocation location when location.Id == database.Id => await MutateAsync(key, location.EngineKey, write, ct) switch
            {
                HostingSuccess => new AppWritten(location.EngineKey),
                HostingError error => error,
            },
            AppDatabaseLocation => Unavailable,
            HostingError error => error,
        };
    }

    private async ValueTask<HostingResult> MutateAsync(AppKey key, string db, AppWrite write, CancellationToken ct)
    {
        var table = write.Collection;
        if (write.Op == "delete")
        {
            return await engine.DeleteDocumentConditionalAsync(db, table, write.Id, write.Expected, ct) switch
            {
                DocumentDeleted => new HostingSuccess(),
                PreconditionFailed or DocumentNotFound or ForeignKeyFailure => HostingError.Conflict(),
                CollectionNotFound => Missing,
                EngineValidationFailure => HostingError.Invalid("Invalid document version."),
                StorageFailure => HostingError.Storage(),
            };
        }

        var data = write.Data!.Value;
        var size = JsonSerializer.SerializeToUtf8Bytes(data, HostingJson.Options).Length;
        if (size > HostingLimits.MaxRequestBytes)
        {
            return HostingError.Invalid("Application document writes are limited to 64 KiB.");
        }
        if (write.Op == "replace")
        {
            return await engine.GetDocumentAsync(db, table, write.Id, cancellationToken: ct) switch
            {
                StoredDocument previous when previous.UpdatedAt.ToString("O", CultureInfo.InvariantCulture) == write.Expected =>
                    await quota.WriteAsync(key, size - JsonSerializer.SerializeToUtf8Bytes(previous.Data, HostingJson.Options).Length,
                        token => ReplaceAsync(db, write, data, token), ct),
                StoredDocument or DocumentNotFound => HostingError.Conflict(),
                CollectionNotFound => Missing,
                EngineValidationFailure or StorageFailure => HostingError.Storage(),
            };
        }

        if (!hosting.LinkProjects)
        {
            var created = await engine.CreateCollectionAsync(db, new CreateCollectionRequest(table), ct);
            var ready = created switch
            {
                CollectionAlreadyExists or CollectionDefinition => true,
                EngineValidationFailure or StorageFailure => false,
            };
            if (!ready)
            {
                return HostingError.Storage();
            }
        }
        return await quota.WriteAsync(key, size, async token =>
            await engine.InsertDocumentAsync(db, table, data, write.Id, token) switch
            {
                StoredDocument => new HostingSuccess(),
                DocumentNotFound or UniqueConstraintFailure or ForeignKeyFailure => HostingError.Conflict(),
                CollectionNotFound => Missing,
                EngineValidationFailure => HostingError.Invalid("The document does not match the collection."),
                StorageFailure => HostingError.Storage(),
            }, ct);
    }

    private async ValueTask<HostingResult> ReplaceAsync(string db, AppWrite write, JsonElement data, CancellationToken ct) =>
        await engine.UpdateDocumentConditionalAsync(db, write.Collection, write.Id, data, false, write.Expected, ct) switch
        {
            StoredDocument => new HostingSuccess(),
            DocumentNotFound or PreconditionFailed or UniqueConstraintFailure or ForeignKeyFailure => HostingError.Conflict(),
            CollectionNotFound => Missing,
            EngineValidationFailure => HostingError.Invalid("The document does not match the collection."),
            StorageFailure => HostingError.Storage(),
        };
}
