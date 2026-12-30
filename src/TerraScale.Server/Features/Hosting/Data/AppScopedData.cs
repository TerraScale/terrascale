using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Data;

public readonly union AppScopedGetOutcome(StoredDocument, DocumentNotFound, CollectionNotFound, HostFailure);

public readonly union AppScopedQueryOutcome(QueryResponse, CollectionNotFound, HostFailure);

public readonly union AppScopedAggregateOutcome(AggregateResponse, CollectionNotFound, HostFailure);

public readonly union AppScopedVectorOutcome(VectorSearchResult, CollectionNotFound, HostFailure);

public readonly union AppScopedWriteOutcome(StoredDocument, CollectionNotFound, HostFailure);

public readonly union AppScopedDeleteOutcome(DocumentDeleted, CollectionNotFound, HostFailure);

public readonly union AppScopedBulkOutcome(BulkWriteResponse, BulkWriteLimitExceeded, CollectionNotFound, HostFailure);

public readonly union AppScopedTransactionOutcome(TransactionResponse, CollectionNotFound, HostFailure);

public sealed partial class AppScopedData
{
    private const string QueryCursorKind = "query";
    private const string AggregateCursorKind = "aggregate";
    private const int MaxAtomicRetries = 4;

    private readonly AppDataAccess _access;
    private readonly AppKey _appKey;
    private readonly AppDataTarget _target;
    private readonly DocumentEngine _engine;
    private readonly TemplateDatabaseRead? _template;

    internal AppScopedData(
        AppDataAccess access,
        AppKey appKey,
        AppDataTarget target,
        DocumentEngine engine,
        TemplateDatabaseRead? template)
    {
        _access = access;
        _appKey = appKey;
        _target = target;
        _engine = engine;
        _template = template;
    }

    public AppDataTarget Target => _target;

    public bool IsRowScoped => _target.RowScope is not null;

    public async ValueTask<AppScopedGetOutcome> GetAsync(
        string collection,
        string id,
        DocumentReadOptions options,
        CancellationToken cancellationToken)
    {
        if (_target.RowScope is not { } scope)
        {
            var rawOutcome = _template is { } template
                ? template.Document(collection, id, options)
                : await _engine.GetDocumentAsync(_target.EngineKey, collection, id, options.Include, options.Select, cancellationToken).ConfigureAwait(false);
            return rawOutcome switch
            {
                StoredDocument doc => doc,
                DocumentNotFound missing => missing,
                CollectionNotFound missing => missing,
                EngineValidationFailure invalid => AppDataAccess.MapValidation(invalid),
                StorageFailure failure => AppDataAccess.MapStorage(failure),
            };
        }

        if (AppRowScoping.ValidateNoInclude(options.Include) is { } includeFailure)
        {
            return includeFailure;
        }

        if (AppRowScoping.ValidateNoRelations(options.Select) is { } selectFailure)
        {
            return selectFailure;
        }

        switch (await ValidateCollectionAsync(collection, scope, cancellationToken).ConfigureAwait(false))
        {
            case CollectionNotFound missing:
                return missing;
            case HostFailure failure:
                return failure;
            case CollectionDefinition:
                break;
        }

        var query = new QueryRequest(
            Where: AppRowScoping.TenantAndId(scope, id),
            Select: options.Select,
            Limit: 1,
            Offset: 0,
            IncludeTotal: false);
        var outcome = _template is { } scopedTemplate
            ? scopedTemplate.Query(collection, query)
            : await _engine.QueryAsync(_target.EngineKey, collection, query, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            QueryResponse { Items: [var doc] } => doc,
            QueryResponse => new DocumentNotFound(collection, id),
            CollectionNotFound missing => missing,
            EngineValidationFailure invalid => AppDataAccess.MapValidation(invalid),
            StorageFailure failure => AppDataAccess.MapStorage(failure),
        };
    }

    public async ValueTask<AppScopedQueryOutcome> GetManyAsync(
        string collection,
        IReadOnlyList<string> distinctIds,
        DocumentReadOptions options,
        CancellationToken cancellationToken)
    {
        if (_target.RowScope is { } scope)
        {
            if (AppRowScoping.ValidateNoInclude(options.Include) is { } includeFailure)
            {
                return includeFailure;
            }

            if (AppRowScoping.ValidateNoRelations(options.Select) is { } selectFailure)
            {
                return selectFailure;
            }

            switch (await ValidateCollectionAsync(collection, scope, cancellationToken).ConfigureAwait(false))
            {
                case CollectionNotFound missing:
                    return missing;
                case HostFailure failure:
                    return failure;
                case CollectionDefinition:
                    break;
            }

            if (distinctIds.Count == 0)
            {
                return new QueryResponse([], -1, 0, 0);
            }

            var scopedQuery = new QueryRequest(
                Where: AppRowScoping.TenantAndIds(scope, distinctIds),
                Select: options.Select,
                Limit: distinctIds.Count,
                Offset: 0,
                IncludeTotal: false);
            var scopedOutcome = _template is { } scopedTemplate
                ? scopedTemplate.Query(collection, scopedQuery)
                : await _engine.QueryAsync(_target.EngineKey, collection, scopedQuery, cancellationToken).ConfigureAwait(false);
            return MapQueryOutcome(scopedOutcome, collection, scope: null);
        }

        if (distinctIds.Count == 0)
        {
            if (_template is { } emptyTemplate)
            {
                return emptyTemplate.Find(collection) is null
                    ? new CollectionNotFound(collection)
                    : new QueryResponse([], -1, 0, 0);
            }

            return await _access.GetCollectionSchemaAsync(_target, null, collection, cancellationToken).ConfigureAwait(false) switch
            {
                CollectionDefinition => new QueryResponse([], -1, 0, 0),
                CollectionNotFound missing => missing,
                HostFailure failure => failure,
            };
        }

        var idsElement = JsonSerializer.SerializeToElement(distinctIds, ServerJson.Options);
        var query = new QueryRequest(
            Where: new FilterNode(FilterOperator.In, "id", idsElement),
            Include: options.Include,
            Select: options.Select,
            Limit: distinctIds.Count,
            Offset: 0,
            IncludeTotal: false);
        var outcome = _template is { } template
            ? template.Query(collection, query)
            : await _engine.QueryAsync(_target.EngineKey, collection, query, cancellationToken).ConfigureAwait(false);
        return MapQueryOutcome(outcome, collection, scope: null);
    }

    public async ValueTask<AppScopedQueryOutcome> QueryAsync(
        string collection,
        QueryRequest request,
        CancellationToken cancellationToken)
    {
        if (_target.RowScope is not { } scope)
        {
            var rawOutcome = _template is { } template
                ? template.Query(collection, request)
                : await _engine.QueryAsync(_target.EngineKey, collection, request, cancellationToken).ConfigureAwait(false);
            return MapQueryOutcome(rawOutcome, collection, scope: null);
        }

        if (AppRowScoping.ValidateNoInclude(request.Include) is { } includeFailure)
        {
            return includeFailure;
        }

        if (AppRowScoping.ValidateNoRelations(request.Sort) is { } sortFailure)
        {
            return sortFailure;
        }

        if (AppRowScoping.ValidateNoRelations(request.Select) is { } selectFailure)
        {
            return selectFailure;
        }

        var scopedFilter = AppRowScoping.ScopeFilter(scope, request.Where);
        if (scopedFilter is not AppScopedFilter ok)
        {
            return scopedFilter switch
            {
                HostFailure filterFailure => filterFailure,
                AppScopedFilter => HostFailure.Internal(),
            };
        }

        var scopedWhere = ok.Where;

        switch (await ValidateCollectionAsync(collection, scope, cancellationToken).ConfigureAwait(false))
        {
            case CollectionNotFound missing:
                return missing;
            case HostFailure failure:
                return failure;
            case CollectionDefinition:
                break;
        }

        var cursor = request.Cursor;
        if (cursor is not null)
        {
            if (!_access.TryUnsealCursor(_appKey, _target.EngineKey, collection, QueryCursorKind, scope, cursor, out var unsealed))
            {
                return HostFailure.Invalid("Cursor is invalid.");
            }

            cursor = unsealed;
        }

        var scopedRequest = request with { Where = scopedWhere, Include = null, Cursor = cursor };
        var outcome = _template is { } scopedTemplate
            ? scopedTemplate.Query(collection, scopedRequest)
            : await _engine.QueryAsync(_target.EngineKey, collection, scopedRequest, cancellationToken).ConfigureAwait(false);
        return MapQueryOutcome(outcome, collection, scope);
    }

    public async ValueTask<AppScopedAggregateOutcome> AggregateAsync(
        string collection,
        AggregateRequest request,
        CancellationToken cancellationToken)
    {
        if (_target.RowScope is not { } scope)
        {
            var rawOutcome = _template is { } template
                ? template.Aggregate(collection, request)
                : await _engine.AggregateAsync(_target.EngineKey, collection, request, cancellationToken).ConfigureAwait(false);
            return MapAggregateOutcome(rawOutcome, collection, scope: null);
        }

        if (AppRowScoping.ValidateNoRelations(request.Having) is { } havingFailure)
        {
            return havingFailure;
        }

        if (AppRowScoping.ValidateNoRelationsInGroupBy(request.GroupBy) is { } groupFailure)
        {
            return groupFailure;
        }

        if (AppRowScoping.ValidateNoRelations(request.Metrics) is { } metricsFailure)
        {
            return metricsFailure;
        }

        if (AppRowScoping.ValidateNoRelations(request.Sort) is { } sortFailure)
        {
            return sortFailure;
        }

        var scopedFilter = AppRowScoping.ScopeFilter(scope, request.Where);
        if (scopedFilter is not AppScopedFilter ok)
        {
            return scopedFilter switch
            {
                HostFailure filterFailure => filterFailure,
                AppScopedFilter => HostFailure.Internal(),
            };
        }

        var scopedWhere = ok.Where;

        switch (await ValidateCollectionAsync(collection, scope, cancellationToken).ConfigureAwait(false))
        {
            case CollectionNotFound missing:
                return missing;
            case HostFailure failure:
                return failure;
            case CollectionDefinition:
                break;
        }

        var cursor = request.Cursor;
        if (cursor is not null)
        {
            if (!_access.TryUnsealCursor(_appKey, _target.EngineKey, collection, AggregateCursorKind, scope, cursor, out var unsealed))
            {
                return HostFailure.Invalid("Cursor is invalid.");
            }

            cursor = unsealed;
        }

        var scopedRequest = request with { Where = scopedWhere, Cursor = cursor };
        var outcome = _template is { } scopedTemplate
            ? scopedTemplate.Aggregate(collection, scopedRequest)
            : await _engine.AggregateAsync(_target.EngineKey, collection, scopedRequest, cancellationToken).ConfigureAwait(false);
        return MapAggregateOutcome(outcome, collection, scope);
    }

    public async ValueTask<AppScopedQueryOutcome> SearchAsync(
        string collection,
        SearchRequest request,
        CancellationToken cancellationToken)
    {
        if (_target.RowScope is not { } scope)
        {
            var rawOutcome = _template is { } template
                ? template.Search(collection, request)
                : await _engine.SearchAsync(_target.EngineKey, collection, request, cancellationToken).ConfigureAwait(false);
            return MapQueryOutcome(rawOutcome, collection, scope: null);
        }

        if (AppRowScoping.ValidateNoInclude(request.Include) is { } includeFailure)
        {
            return includeFailure;
        }

        var scopedFilter = AppRowScoping.ScopeFilter(scope, request.Where);
        if (scopedFilter is not AppScopedFilter ok)
        {
            return scopedFilter switch
            {
                HostFailure filterFailure => filterFailure,
                AppScopedFilter => HostFailure.Internal(),
            };
        }

        var scopedWhere = ok.Where;

        switch (await ValidateCollectionAsync(collection, scope, cancellationToken).ConfigureAwait(false))
        {
            case CollectionNotFound missing:
                return missing;
            case HostFailure failure:
                return failure;
            case CollectionDefinition:
                break;
        }

        var scopedRequest = request with { Where = scopedWhere, Include = null };
        var outcome = _template is { } scopedTemplate
            ? scopedTemplate.Search(collection, scopedRequest)
            : await _engine.SearchAsync(_target.EngineKey, collection, scopedRequest, cancellationToken).ConfigureAwait(false);
        return MapQueryOutcome(outcome, collection, scope: null);
    }

    public async ValueTask<AppScopedVectorOutcome> VectorSearchAsync(
        string collection,
        VectorSearchRequest request,
        CancellationToken cancellationToken)
    {
        if (_target.RowScope is not { } scope)
        {
            var rawOutcome = _template is { } template
                ? template.VectorSearch(collection, request)
                : await _engine.VectorSearchAsync(_target.EngineKey, collection, request, cancellationToken).ConfigureAwait(false);
            return MapVectorOutcome(rawOutcome);
        }

        var scopedFilter = AppRowScoping.ScopeFilter(scope, request.Where);
        if (scopedFilter is not AppScopedFilter ok)
        {
            return scopedFilter switch
            {
                HostFailure filterFailure => filterFailure,
                AppScopedFilter => HostFailure.Internal(),
            };
        }

        var scopedWhere = ok.Where;

        switch (await ValidateCollectionAsync(collection, scope, cancellationToken).ConfigureAwait(false))
        {
            case CollectionNotFound missing:
                return missing;
            case HostFailure failure:
                return failure;
            case CollectionDefinition:
                break;
        }

        var scopedRequest = request with { Where = scopedWhere };
        var outcome = _template is { } scopedTemplate
            ? scopedTemplate.VectorSearch(collection, scopedRequest)
            : await _engine.VectorSearchAsync(_target.EngineKey, collection, scopedRequest, cancellationToken).ConfigureAwait(false);
        return MapVectorOutcome(outcome);
    }

    private ValueTask<AppDataAccess.SchemaLookupOutcome> ValidateCollectionAsync(
        string collection,
        AppRowScope scope,
        CancellationToken cancellationToken) =>
        _access.ValidateScopedCollectionAsync(_target, _template, collection, scope, cancellationToken);

    private AppScopedQueryOutcome MapQueryOutcome(QueryDocumentsOutcome outcome, string collection, AppRowScope? scope) => outcome switch
    {
        QueryResponse page when scope is not null && page.NextCursor is { Length: > 0 } rawCursor =>
            page with { NextCursor = _access.SealCursor(_appKey, _target.EngineKey, collection, QueryCursorKind, scope, rawCursor) },
        QueryResponse page => page,
        CollectionNotFound missing => missing,
        EngineValidationFailure invalid => AppDataAccess.MapValidation(invalid),
        StorageFailure failure => AppDataAccess.MapStorage(failure),
    };

    private AppScopedAggregateOutcome MapAggregateOutcome(AggregateDocumentsOutcome outcome, string collection, AppRowScope? scope) => outcome switch
    {
        AggregateResponse resp when scope is not null && resp.NextCursor is { Length: > 0 } rawCursor =>
            resp with { NextCursor = _access.SealCursor(_appKey, _target.EngineKey, collection, AggregateCursorKind, scope, rawCursor) },
        AggregateResponse resp => resp,
        CollectionNotFound missing => missing,
        EngineValidationFailure invalid => AppDataAccess.MapValidation(invalid),
        StorageFailure failure => AppDataAccess.MapStorage(failure),
    };

    private static AppScopedVectorOutcome MapVectorOutcome(VectorSearchOutcome outcome) => outcome switch
    {
        VectorSearchResult result => result,
        CollectionNotFound missing => missing,
        EngineValidationFailure invalid => AppDataAccess.MapValidation(invalid),
        VectorSearchBudgetExceeded exceeded => HostFailure.Limit(RequestAuth.SanitizeValidationMessage(exceeded.Message)),
        StorageFailure failure => AppDataAccess.MapStorage(failure),
    };

    private static bool TryParseExpectedTimestamp(string raw, out DateTimeOffset parsed)
    {
        var trimmed = raw.Trim();
        if (trimmed.StartsWith("W/", StringComparison.Ordinal))
        {
            trimmed = trimmed[2..];
        }

        trimmed = trimmed.Trim('"');
        return DateTimeOffset.TryParse(
            trimmed,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out parsed);
    }

    private static string FormatTimestamp(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
}
