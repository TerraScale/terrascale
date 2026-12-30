using System.Text.Json;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    public sealed class EmptyReadView
    {
        private static readonly JsonElement Zero = JsonSerializer.SerializeToElement(0, EngineJson.Options);
        private static readonly JsonElement ZeroText = JsonSerializer.SerializeToElement("0", EngineJson.Options);
        private static readonly JsonElement Null = JsonSerializer.SerializeToElement<object?>(null, EngineJson.Options);
        private readonly Dictionary<string, CollectionDefinition> _schemas;

        public EmptyReadView(IReadOnlyList<CollectionDefinition> collections)
        {
            ArgumentNullException.ThrowIfNull(collections);
            _schemas = collections.ToDictionary(static schema => schema.Name, StringComparer.Ordinal);
        }

        public GetDocumentOutcome Document(string name, string id, IReadOnlyList<IncludeSpec>? include, IReadOnlyList<string>? select)
        {
            if (!Identifiers.IsValidDocumentId(id)) { return new EngineValidationFailure(Identifiers.InvalidDocumentIdMessage); }
            if ((ValidateSelect(select) ?? ValidateIncludes(include)) is { } invalid) { return new EngineValidationFailure(invalid); }
            return _schemas.ContainsKey(name) ? new DocumentNotFound(name, id) : new CollectionNotFound(name);
        }

        public QueryDocumentsOutcome Query(string name, QueryRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (ValidateQueryRequest(name, request) is { } invalid) { return new EngineValidationFailure(invalid); }
            if (!_schemas.TryGetValue(name, out var schema)) { return new CollectionNotFound(name); }
            return CompileQueryPlan(schema, null, request, _schemas) switch
            {
                QueryPlan => new QueryResponse([], request.IncludeTotal ? 0 : -1, request.Limit, request.Offset),
                EngineValidationFailure failure => failure,
            };
        }

        public QueryDocumentsOutcome Search(string name, SearchRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (ValidateSearchRequest(name, request) is { } invalid) { return new EngineValidationFailure(invalid); }
            var search = BuildSafeFtsQuery(request.Query);
            if (search.Tokens > QueryLimits.MaxSearchTokens) { return new EngineValidationFailure(SearchTokensExceededMessage); }
            if (!_schemas.TryGetValue(name, out var schema)) { return new CollectionNotFound(name); }
            if (request.Vector is { } vector && ValidateVectorSearch(schema, new VectorSearchRequest(vector.Field, vector.Vector), _schemas) is { } vectorFailure) { return vectorFailure; }
            var empty = new QueryResponse([], request.IncludeTotal && request.Vector is null ? 0 : -1, request.Limit, request.Offset);
            if (search.Expression.Length == 0) { return empty; }
            return QueryCompiler.CompileWhere(schema, request.Where, _schemas, "t0") switch
            {
                QueryCompileError error => new EngineValidationFailure(error.Message),
                CompiledWhere => empty,
            };
        }

        public CountDocumentsOutcome Count(string name, FilterNode? where)
        {
            if (!_schemas.TryGetValue(name, out var schema)) { return new CollectionNotFound(name); }
            return QueryCompiler.CompileWhere(schema, where, _schemas, "t0") switch
            {
                QueryCompileError error => new EngineValidationFailure(error.Message),
                CompiledWhere => 0L,
            };
        }

        public AggregateDocumentsOutcome Aggregate(string name, AggregateRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (!_schemas.TryGetValue(name, out var schema)) { return new CollectionNotFound(name); }
            if (PrepareAggregateSql(schema, request, _schemas, out _, out _, out _, out _) is { } failure)
            {
                return failure;
            }

            var answer = (request.GroupBy is { Count: > 0 } ? new AggregateResponse([]) : EmptyAggregate(request)) with { Numbers = request.Numbers };
            return request.Explain ? answer with { Plan = new ReadPlan(ReadPlan.ScanAccess, null, false, false, null, DocumentEngine.EmptySummary) } : answer;
        }

        public VectorSearchOutcome VectorSearch(string name, VectorSearchRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (!_schemas.TryGetValue(name, out var schema)) { return new CollectionNotFound(name); }
            return ValidateVectorSearch(schema, request, _schemas) is { } failure
                ? failure
                : new VectorSearchResult(new VectorSearchResponse([]), 0);
        }

        private static AggregateResponse EmptyAggregate(AggregateRequest request)
        {
            var metrics = request.Metrics is { Count: > 0 } chosen ? chosen : [new AggregateMetric("count", AggregateFunction.Count)];
            var zero = request.Numbers == AggregateNumbers.Text ? ZeroText : Zero;
            var row = metrics.ToDictionary(static metric => metric.As, metric => metric.Function == AggregateFunction.Count ? zero : Null, StringComparer.Ordinal);
            return new AggregateResponse([row]);
        }
    }
}
