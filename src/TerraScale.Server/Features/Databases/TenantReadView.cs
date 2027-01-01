using System.Collections.Concurrent;
using Microsoft.Net.Http.Headers;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Databases.SchemaVersions;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public readonly record struct LiveDatabaseRead;

public sealed record TemplateDatabaseRead(string Template, int Version, IReadOnlyList<CollectionDefinition> Collections)
{
    private readonly DocumentEngine.EmptyReadView _reads = new(Collections);

    public CollectionDefinition? Find(string name) =>
        name.Length > 0 ? Collections.FirstOrDefault(collection => string.Equals(collection.Name, name, StringComparison.Ordinal)) : null;

    public GetCollectionOutcome Collection(string name) =>
        Find(name) is { } found ? found : new CollectionNotFound(name);

    public ListIndexesOutcome Indexes(string name)
    {
        if (Find(name) is not { } schema)
        {
            return new CollectionNotFound(name);
        }

        var indexes = new List<IndexInfo>(schema.Indexes.Count + schema.Fields.Count);
        indexes.AddRange(schema.Fields.Where(static field => field.Unique).Select(static field => new IndexInfo($"{field.Name}_unique", [field.Name], true, true)));
        indexes.AddRange(schema.Indexes.Select(static index => new IndexInfo(index.Name, index.Fields, index.Unique, false)));
        return indexes;
    }

    public GetDocumentOutcome Document(string collection, string id, DocumentReadOptions options) =>
        _reads.Document(collection, id, options.Include, options.Select);

    public QueryDocumentsOutcome Query(string collection, QueryRequest request) => _reads.Query(collection, request);

    public QueryDocumentsOutcome Search(string collection, SearchRequest request) => _reads.Search(collection, request);

    public CountDocumentsOutcome Count(string collection, QueryRequest query) => _reads.Count(collection, query.Where);

    public AggregateDocumentsOutcome Aggregate(string collection, AggregateRequest request) => _reads.Aggregate(collection, request);

    public VectorSearchOutcome VectorSearch(string collection, VectorSearchRequest request) => _reads.VectorSearch(collection, request);
}

public readonly union TenantReadOutcome(LiveDatabaseRead, TemplateDatabaseRead, ApiServiceUnavailable);

public sealed class TenantReadView(ReplicationCoordinator coordinator, SchemaTemplateStore templates)
{
    private const int MaxCachedViews = 4096;

    private readonly ConcurrentDictionary<(string ProjectId, string Template, int Version), TemplateDatabaseRead> _views = new();

    public ValueTask<TenantReadOutcome> ResolveAsync(DatabaseInfo database, string engineKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(database);
        if (database.Tenant is not { Template: { Length: > 0 } template, Version: { } version }
            || !SchemaRolloutService.IsCatalogPending(database)
            || coordinator.HoldsCompleteCopy(engineKey))
        {
            return ValueTask.FromResult<TenantReadOutcome>(new LiveDatabaseRead());
        }

        return _views.TryGetValue((database.ProjectId, template, version), out var cached)
            ? ValueTask.FromResult<TenantReadOutcome>(cached)
            : LoadAsync(database.ProjectId, template, version, cancellationToken);
    }

    private async ValueTask<TenantReadOutcome> LoadAsync(string projectId, string template, int version, CancellationToken cancellationToken)
    {
        var loaded = await templates.GetAsync(projectId, template, version, cancellationToken);
        return loaded switch
        {
            StoredSchemaTemplate stored => Remember(stored),
            SchemaTemplateMissing or SchemaVersionStorageFailure => new ApiServiceUnavailable(
                "The reserved schema version is unavailable on this node. Retry the request.", "schema_unavailable", TimeSpan.FromSeconds(1)),
        };
    }

    private TenantReadOutcome Remember(StoredSchemaTemplate stored)
    {
        if (SchemaPlanner.PlanFresh(stored.Collections) is not SchemaPlan { Blockers.Count: 0 })
        {
            return new ApiServiceUnavailable("The reserved schema requires review.", "schema_activation_blocked");
        }

        var view = new TemplateDatabaseRead(
            stored.Name,
            stored.Version,
            [.. stored.Collections
                .Select(static request => new CollectionDefinition(request.Name, request.Mode, request.Fields ?? [], request.Indexes ?? [], request.Relations ?? [], CollectionDescription.Normalize(request.Description), request.SearchUndeclared))
                .OrderBy(static collection => collection.Name, StringComparer.Ordinal)]);
        if (_views.Count >= MaxCachedViews)
        {
            _views.Clear();
        }

        _views[(stored.ProjectId, stored.Name, stored.Version)] = view;
        return view;
    }
}

public sealed class TemplateExportResult(string collection, CollectionExportFormat format) : IResult
{
    private static readonly byte[] EmptyArray = "[]"u8.ToArray();

    public async Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        var response = httpContext.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = format.ContentType;
        response.Headers.CacheControl = "no-store";
        response.Headers[HeaderNames.XContentTypeOptions] = "nosniff";
        var disposition = new ContentDispositionHeaderValue("attachment");
        disposition.SetHttpFileName($"{collection}.{format.Name}");
        response.Headers.ContentDisposition = disposition.ToString();
        if (!format.LineDelimited)
        {
            await response.Body.WriteAsync(EmptyArray, httpContext.RequestAborted);
        }
    }
}

public static class TemplateReadResults
{
    public static IResult Document(HttpContext context, GetDocumentOutcome outcome)
    {
        Prepare(context);
        return outcome switch
        {
            StoredDocument document => DirectJson.Document(document),
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            DocumentNotFound dnf => RequestAuth.MapEngineError(dnf),
            EngineValidationFailure v => RequestAuth.MapEngineError(v),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
    }

    public static IResult Query(HttpContext context, QueryDocumentsOutcome outcome)
    {
        Prepare(context);
        return outcome switch
        {
            QueryResponse response => DirectJson.Query(response),
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            EngineValidationFailure v => RequestAuth.MapEngineError(v),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
    }

    public static IResult Count(HttpContext context, CountDocumentsOutcome outcome)
    {
        Prepare(context);
        return outcome switch
        {
            long count => DirectJson.Count(count),
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            EngineValidationFailure v => RequestAuth.MapEngineError(v),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
    }

    public static IResult Aggregate(HttpContext context, AggregateDocumentsOutcome outcome)
    {
        Prepare(context);
        return outcome switch
        {
            AggregateResponse response => DirectJson.Aggregate(response),
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            EngineValidationFailure v => RequestAuth.MapEngineError(v),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
    }

    public static IResult Export(TemplateDatabaseRead template, string collection, ExportPlan plan) =>
        template.Find(collection) is null
            ? RequestAuth.MapEngineError(new CollectionNotFound(collection))
            : new TemplateExportResult(collection, plan.Format);

    private static void Prepare(HttpContext context)
    {
        ReadCacheHeaders.ApplyNoStore(context.Response);
        ParsedDatabaseRouteFeature.RecordDocumentWork(context);
    }
}
