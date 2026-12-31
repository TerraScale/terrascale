using System.Diagnostics;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Functions.Runtime;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Functions.Host;

public sealed record ResolvedDatabase(string Logical, string Name, string EngineKey, DatabaseInfo Info);

public readonly union DatabaseResolution(ResolvedDatabase, HostCallRefusal);

public sealed record HostCallRefusal(HostCallResult Answer)
{
    public static HostCallResult Of(DatabaseResolution resolution) => resolution switch
    {
        HostCallRefusal refusal => refusal.Answer,
        ResolvedDatabase => HostAnswers.Unavailable("The server reached an unexpected state."),
    };
}

public sealed partial class FunctionHost
{
    private async ValueTask<DatabaseResolution> ResolveAsync(JsonElement request, bool write, CancellationToken cancellationToken, bool granted = false)
    {
        var logical = Text(request, "database");
        if (logical is null || !Identifiers.IsValidName(logical))
        {
            return new HostCallRefusal(HostAnswers.Invalid("A database name is required."));
        }

        if (request.TryGetProperty("tenant", out var tenant) && tenant.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            return new HostCallRefusal(HostAnswers.Invalid("Tenant databases cannot be reached from functions yet."));
        }

        var scope = write ? "write" : "read";
        var allowed = granted || (write ? context.CanWrite("database", logical) : context.CanRead("database", logical));
        if (!allowed)
        {
            return new HostCallRefusal(HostAnswers.Denied("database", $"{logical}:{scope}", $"This function has no {scope} grant for the database {logical}. An Admin can add it in the function settings."));
        }

        var name = context.DatabaseFor(logical);
        if (PlatformIdentity.IsHiddenDatabase(context.ProjectId, name))
        {
            return new HostCallRefusal(HostAnswers.Denied("database", $"{logical}:{scope}", $"The database {name} is internal to TerraScale."));
        }

        return await services.CatchUp.FindDatabaseAsync(context.ProjectId, name, cancellationToken) switch
        {
            DatabaseInfo db when !DatabaseReadiness.IsReady(db) => new HostCallRefusal(HostAnswers.Conflict(DatabaseReadiness.Code)),
            DatabaseInfo { IsStrong: true } => new HostCallRefusal(HostAnswers.Invalid($"The database {name} is strongly consistent, which functions cannot reach yet. Use the HTTP API or an SDK.")),
            DatabaseInfo { Tenant: null } database => await HeldHereAsync(new ResolvedDatabase(logical, database.Name, SystemStore.ResolveEngineKey(context.ProjectId, database.Name), database), database.Regions, cancellationToken),
            DatabaseInfo => new HostCallRefusal(HostAnswers.Invalid($"The database {name} is a tenant database, which functions cannot reach yet.")),
            SystemNotFound => new HostCallRefusal(HostAnswers.Invalid($"The database {name} does not exist in this project.")),
            SystemStorageError or Replication.PeersUndecided => new HostCallRefusal(HostAnswers.Unavailable("The project's databases could not be read right now.")),
        };
    }

    private async ValueTask<DatabaseResolution> HeldHereAsync(ResolvedDatabase database, IReadOnlyList<string> regions, CancellationToken cancellationToken) =>
        !DatabaseRegions.AllowsRegion(regions, services.Server.Region)
            ? new HostCallRefusal(HostAnswers.Unavailable($"The database {database.Name} is in {string.Join(", ", regions)}, and this call runs in {services.Server.Region}. Call the function again."))
            : await services.Replication.PassReadGateAsync(database.EngineKey, cancellationToken) switch
            {
                GateOpen or GateStale => database,
                GateCatchingUp or GateUnavailable => new HostCallRefusal(HostAnswers.Unavailable($"This server is still copying the database {database.Name}. Call the function again shortly.")),
                GateMissing => new HostCallRefusal(HostAnswers.Unavailable(ReplicationCoordinator.DataMissingMessage)),
            };

    private static bool CollectionName(JsonElement request, out string collection)
    {
        collection = Text(request, "collection") ?? string.Empty;
        return Identifiers.IsValidName(collection);
    }

    private async ValueTask<HostCallResult> GetAsync(JsonElement request, CancellationToken cancellationToken)
    {
        var resolved = await ResolveAsync(request, false, cancellationToken);
        if (resolved is not ResolvedDatabase db)
        {
            return HostCallRefusal.Of(resolved);
        }

        var id = Text(request, "id");
        if (!CollectionName(request, out var collection) || id is null || !Identifiers.IsValidDocumentId(id))
        {
            return HostAnswers.Invalid("db.get needs a collection and a valid document id.");
        }

        var watch = Stopwatch.StartNew();
        var outcome = await services.Engine.GetDocumentAsync(db.EngineKey, collection, id, cancellationToken: cancellationToken);
        Meter(db.Name, EndpointGroups.Documents, watch, 0, 0, 1, 0);
        return outcome switch
        {
            StoredDocument document => HostAnswers.Document(document),
            DocumentNotFound => HostAnswers.NotFound(),
            CollectionNotFound missing => HostAnswers.Engine(missing),
            EngineValidationFailure invalid => HostAnswers.Engine(invalid),
            StorageFailure failure => HostAnswers.Engine(failure),
        };
    }

    private async ValueTask<HostCallResult> QueryAsync(JsonElement request, CancellationToken cancellationToken)
    {
        var resolved = await ResolveAsync(request, false, cancellationToken);
        if (resolved is not ResolvedDatabase db)
        {
            return HostCallRefusal.Of(resolved);
        }

        if (!CollectionName(request, out var collection) || Parse<QueryRequest>(request, "query", "{}") is not { } query)
        {
            return HostAnswers.Invalid("db.query needs a collection and a query object.");
        }

        var watch = Stopwatch.StartNew();
        var outcome = await services.Engine.QueryAsync(db.EngineKey, collection, query, cancellationToken);
        return outcome switch
        {
            QueryResponse page => Metered(page, db, EndpointGroups.Queries, watch),
            CollectionNotFound missing => HostAnswers.Engine(missing),
            EngineValidationFailure invalid => HostAnswers.Engine(invalid),
            StorageFailure failure => HostAnswers.Engine(failure),
        };
    }

    private HostCallResult Metered(QueryResponse page, ResolvedDatabase db, string group, Stopwatch watch)
    {
        Meter(db.Name, group, watch, 0, 0, page.Items.Count, 0);
        return HostAnswers.Documents(page);
    }

    private async ValueTask<HostCallResult> SearchAsync(JsonElement request, CancellationToken cancellationToken)
    {
        var resolved = await ResolveAsync(request, false, cancellationToken);
        if (resolved is not ResolvedDatabase db)
        {
            return HostCallRefusal.Of(resolved);
        }

        if (!CollectionName(request, out var collection) || Parse<SearchRequest>(request, "search", null) is not { } search)
        {
            return HostAnswers.Invalid("db.search needs a collection and a search object.");
        }

        var watch = Stopwatch.StartNew();
        var outcome = await services.Engine.SearchAsync(db.EngineKey, collection, search, cancellationToken);
        return outcome switch
        {
            QueryResponse page => Metered(page, db, EndpointGroups.Search, watch),
            CollectionNotFound missing => HostAnswers.Engine(missing),
            EngineValidationFailure invalid => HostAnswers.Engine(invalid),
            StorageFailure failure => HostAnswers.Engine(failure),
        };
    }

    private async ValueTask<HostCallResult> VectorAsync(JsonElement request, CancellationToken cancellationToken)
    {
        var resolved = await ResolveAsync(request, false, cancellationToken);
        if (resolved is not ResolvedDatabase db)
        {
            return HostCallRefusal.Of(resolved);
        }

        if (!CollectionName(request, out var collection) || Parse<VectorSearchRequest>(request, "vector", null) is not { } vector)
        {
            return HostAnswers.Invalid("db.vector needs a collection and a vector search object.");
        }

        var watch = Stopwatch.StartNew();
        var outcome = await services.Engine.VectorSearchAsync(db.EngineKey, collection, vector, cancellationToken);
        switch (outcome)
        {
            case VectorSearchResult result:
                Meter(db.Name, EndpointGroups.Search, watch, 0, 0, Math.Max(1, result.Response.Items.Count), 0);
                return HostAnswers.Value("documents", result.Response);
            case CollectionNotFound missing:
                return HostAnswers.Engine(missing);
            case EngineValidationFailure invalid:
                return HostAnswers.Engine(invalid);
            case VectorSearchBudgetExceeded:
                return HostAnswers.Invalid("The vector search needed more work than one request may use; narrow it with a filter or a smaller limit.");
            case StorageFailure failure:
                return HostAnswers.Engine(failure);
        }

        return HostAnswers.Unavailable("The vector search did not answer.");
    }

    private async ValueTask<HostCallResult> AggregateAsync(JsonElement request, CancellationToken cancellationToken)
    {
        var resolved = await ResolveAsync(request, false, cancellationToken);
        if (resolved is not ResolvedDatabase db)
        {
            return HostCallRefusal.Of(resolved);
        }

        if (!CollectionName(request, out var collection) || Parse<AggregateRequest>(request, "aggregate", null) is not { } aggregate)
        {
            return HostAnswers.Invalid("db.aggregate needs a collection and an aggregate object.");
        }

        var watch = Stopwatch.StartNew();
        var outcome = await services.Engine.AggregateAsync(db.EngineKey, collection, aggregate, cancellationToken);
        switch (outcome)
        {
            case AggregateResponse rows:
                Meter(db.Name, EndpointGroups.Aggregate, watch, 0, 0, Math.Max(1, rows.Rows.Count), 0);
                return HostAnswers.Value("value", rows);
            case CollectionNotFound missing:
                return HostAnswers.Engine(missing);
            case EngineValidationFailure invalid:
                return HostAnswers.Engine(invalid);
            case StorageFailure failure:
                return HostAnswers.Engine(failure);
        }

        return HostAnswers.Unavailable("The aggregate did not answer.");
    }

    private static T? Parse<T>(JsonElement request, string name, string? fallback)
        where T : class
    {
        try
        {
            if (request.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object)
            {
                return value.Deserialize<T>(ServerJson.Options);
            }

            return fallback is null ? null : JsonSerializer.Deserialize<T>(fallback, ServerJson.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async ValueTask<HostCallResult> WriteAsync(JsonElement request, CancellationToken cancellationToken)
    {
        var resolved = await ResolveAsync(request, true, cancellationToken);
        if (resolved is not ResolvedDatabase db)
        {
            return HostCallRefusal.Of(resolved);
        }

        if (ReadWrite(request) is not { } write)
        {
            return HostAnswers.Invalid("db.write needs a write object with op, collection, id and data.");
        }

        if (context.DryRun)
        {
            context.Discarded();
            return DryRunAnswer(write);
        }

        var watch = Stopwatch.StartNew();
        var answer = await ApplyAsync(db, write, cancellationToken);
        Meter(db.Name, EndpointGroups.Documents, watch, write.Data?.GetRawText().Length ?? 0, 0, 0, 1);
        return answer;
    }

    private HostCallResult DryRunAnswer(HostWrite write)
    {
        if (write.Op == "delete")
        {
            return HostAnswers.Ok();
        }

        var now = services.Time.GetUtcNow();
        var data = write.Data is { ValueKind: JsonValueKind.Object } body
            ? body.EnumerateObject().Where(static property => property.Name != "id").ToDictionary(static property => property.Name, static property => property.Value.Clone(), StringComparer.Ordinal)
            : new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        return HostAnswers.Document(new StoredDocument(write.Id ?? Ulid.NewUlid(now).ToString(), now, now, data));
    }

    private async ValueTask<HostCallResult> ApplyAsync(ResolvedDatabase db, HostWrite write, CancellationToken cancellationToken)
    {
        var engine = services.Engine;
        var data = write.Data ?? default;
        switch (write.Op)
        {
            case "insert":
                return Written(await engine.InsertDocumentAsync(db.EngineKey, write.Collection, data, write.Id, cancellationToken));
            case "update" when write.ExpectedVersion is { } expected:
                return Conditional(await engine.UpdateDocumentConditionalAsync(db.EngineKey, write.Collection, write.Id!, data, true, expected, cancellationToken));
            case "update":
                return Written(await engine.UpdateDocumentAsync(db.EngineKey, write.Collection, write.Id!, data, true, cancellationToken));
            case "upsert" when write.ExpectedVersion is { } expected:
                return Conditional(await engine.UpdateDocumentConditionalAsync(db.EngineKey, write.Collection, write.Id!, data, false, expected, cancellationToken));
            case "upsert":
                return Written(await engine.UpsertDocumentAsync(db.EngineKey, write.Collection, write.Id!, data, cancellationToken));
            case "delete" when write.ExpectedVersion is { } expected:
                return await engine.DeleteDocumentConditionalAsync(db.EngineKey, write.Collection, write.Id!, expected, cancellationToken) switch
                {
                    DocumentDeleted => HostAnswers.Ok(),
                    DocumentNotFound => HostAnswers.NotFound(),
                    PreconditionFailed => HostAnswers.Conflict("The document changed since the expected version."),
                    CollectionNotFound missing => HostAnswers.Engine(missing),
                    EngineValidationFailure invalid => HostAnswers.Engine(invalid),
                    ForeignKeyFailure foreign => HostAnswers.Engine(foreign),
                    StorageFailure failure => HostAnswers.Engine(failure),
                };
            case "delete":
                return await engine.DeleteDocumentAsync(db.EngineKey, write.Collection, write.Id!, cancellationToken) switch
                {
                    DocumentDeleted => HostAnswers.Ok(),
                    DocumentNotFound => HostAnswers.NotFound(),
                    CollectionNotFound missing => HostAnswers.Engine(missing),
                    ForeignKeyFailure foreign => HostAnswers.Engine(foreign),
                    StorageFailure failure => HostAnswers.Engine(failure),
                };
            default:
                return HostAnswers.Invalid($"The write op {write.Op} is not insert, update, upsert or delete.");
        }
    }

    private static HostCallResult Written(WriteDocumentOutcome outcome) => outcome switch
    {
        StoredDocument document => HostAnswers.Document(document),
        CollectionNotFound missing => HostAnswers.Engine(missing),
        DocumentNotFound => HostAnswers.NotFound(),
        EngineValidationFailure invalid => HostAnswers.Engine(invalid),
        UniqueConstraintFailure unique => HostAnswers.Engine(unique),
        ForeignKeyFailure foreign => HostAnswers.Engine(foreign),
        StorageFailure failure => HostAnswers.Engine(failure),
    };

    private static HostCallResult Conditional(ConditionalWriteOutcome outcome) => outcome switch
    {
        StoredDocument document => HostAnswers.Document(document),
        CollectionNotFound missing => HostAnswers.Engine(missing),
        DocumentNotFound => HostAnswers.NotFound(),
        PreconditionFailed => HostAnswers.Conflict("The document changed since the expected version."),
        EngineValidationFailure invalid => HostAnswers.Engine(invalid),
        UniqueConstraintFailure unique => HostAnswers.Engine(unique),
        ForeignKeyFailure foreign => HostAnswers.Engine(foreign),
        StorageFailure failure => HostAnswers.Engine(failure),
    };

    internal static HostWrite? ReadWrite(JsonElement request)
    {
        if (!request.TryGetProperty("write", out var write) || write.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var op = Text(write, "op");
        var collection = Text(write, "collection");
        var id = Text(write, "id");
        var expected = Text(write, "expectedVersion");
        JsonElement? data = write.TryGetProperty("data", out var body) && body.ValueKind == JsonValueKind.Object ? body.Clone() : null;
        if (op is not ("insert" or "update" or "upsert" or "delete") || collection is null || !Identifiers.IsValidName(collection))
        {
            return null;
        }

        if ((op != "insert" && (id is null || !Identifiers.IsValidDocumentId(id))) || (id is not null && !Identifiers.IsValidDocumentId(id)))
        {
            return null;
        }

        if (op != "delete" && data is null)
        {
            return null;
        }

        if (data is { } payload && payload.GetRawText().Length > MaxDocumentBytes)
        {
            return null;
        }

        return new HostWrite(op, collection, id, data, expected);
    }
}

public sealed record HostWrite(string Op, string Collection, string? Id, JsonElement? Data, string? ExpectedVersion);
