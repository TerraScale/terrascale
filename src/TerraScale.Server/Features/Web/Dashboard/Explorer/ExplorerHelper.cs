using System.Buffers;
using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Web.WebShared;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Dashboard.Explorer;

public readonly record struct ExplorerScopeRequest(string ProjectId, string Database, string Collection);

public readonly record struct ExplorerScope(string ProjectId, string Database, string EngineKey, string Collection);

public readonly record struct ExplorerSignInRequired(string Reason);

public readonly record struct ExplorerRejected(string Message);

public readonly union ExplorerScopeOutcome(ExplorerScope, ExplorerSignInRequired, ExplorerRejected);

public readonly record struct ExplorerInputInvalid(string Message);

public readonly record struct ExplorerNoFilter;

public readonly union ExplorerFilterOutcome(FilterNode, ExplorerNoFilter, ExplorerInputInvalid);

public readonly union ExplorerRunRequest(QueryRequest, SearchRequest, AggregateRequest, ExplorerInputInvalid);

public sealed record ExplorerDocumentsView(string Mode, QueryResponse Response, IReadOnlyList<string> Included, double ElapsedMs);

public sealed record ExplorerAggregateView(AggregateResponse Response, double ElapsedMs);

public readonly record struct ExplorerRunFailed(string Message);

public readonly union ExplorerRunOutcome(ExplorerDocumentsView, ExplorerAggregateView, ExplorerRunFailed);

public static class ExplorerHelper
{
    public const string ModeQuery = "query";
    public const string ModeSearch = "search";
    public const string ModeAggregate = "aggregate";
    public const int DefaultLimit = 25;
    public const string DefaultAlias = "value";
    public const string SchemalessTemplate = "{\n  \"title\": \"Hello TerraScale\"\n}";

    private const int MaxLimit = 1000;
    private const string LoginUrl = "/login";

    private static readonly JsonWriterOptions CompactOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly JsonWriterOptions IndentedOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Indented = true,
    };

    public static async ValueTask<JsonElementOutcome> ReadSignalsAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var outcome = await WebSignals.ReadDocumentAsync(context, cancellationToken);
        return outcome switch
        {
            JsonDocument document => CloneRoot(document),
            InvalidSignalPayload invalid => invalid,
            null => new InvalidSignalPayload("Missing signals payload."),
        };
    }

    public static async ValueTask<ExplorerScopeOutcome> ResolveScopeAsync(
        RequestAuth auth,
        SystemStore systemStore,
        HttpContext context,
        ExplorerScopeRequest request,
        CancellationToken cancellationToken)
    {
        var session = await WebSession.ResolveUserAsync(auth, context, cancellationToken);
        return session switch
        {
            AuthenticatedUser => await AuthorizeAsync(auth, systemStore, context, request, cancellationToken),
            UnauthorizedCaller unauthorized => new ExplorerSignInRequired(unauthorized.Reason),
            null => new ExplorerSignInRequired("Missing session."),
        };
    }

    public static ExplorerScopeRequest ScopeFromSignals(JsonElement signals) => new(
        WebSignals.GetString(signals, "activeProjectId"),
        WebSignals.GetString(signals, "expDb"),
        WebSignals.GetString(signals, "expCol"));

    public static string Pick(string preferred, string fallback) => preferred.Length > 0 ? preferred : fallback;

    public static ExplorerRunRequest BuildRequest(JsonElement signals)
    {
        var mode = WebSignals.GetString(signals, "queryMode");
        return mode switch
        {
            ModeSearch => new SearchRequest(
                WebSignals.GetString(signals, "searchQuery"),
                WebSignals.GetInt(signals, "queryLimit", DefaultLimit),
                WebSignals.GetInt(signals, "queryOffset", 0)),
            ModeAggregate => BuildAggregate(signals),
            ModeQuery or "" => BuildQuery(signals),
            _ => new ExplorerInputInvalid($"Unknown query mode '{mode}'."),
        };
    }

    public static ExplorerRunRequest RefreshRequest(JsonElement signals) =>
        new QueryRequest(Limit: Math.Clamp(WebSignals.GetInt(signals, "queryLimit", DefaultLimit), 1, MaxLimit), Offset: 0);

    public static async ValueTask<ExplorerRunOutcome> RunAsync(
        DocumentEngine engine,
        ExplorerScope scope,
        ExplorerRunRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(engine);
        var started = Stopwatch.GetTimestamp();
        return request switch
        {
            QueryRequest query => await RunQueryAsync(engine, scope, query, started, cancellationToken),
            SearchRequest search => await RunSearchAsync(engine, scope, search, started, cancellationToken),
            AggregateRequest aggregate => await RunAggregateAsync(engine, scope, aggregate, started, cancellationToken),
            ExplorerInputInvalid invalid => new ExplorerRunFailed(invalid.Message),
            null => new ExplorerRunFailed("No query to run."),
        };
    }

    public static IResult LoginRedirect() =>
        DatastarSse.Stream((sse, cancellationToken) => DatastarSse.RedirectAsync(sse, LoginUrl, cancellationToken));

    public static IResult Toast(string kind, string message) =>
        DatastarSse.Stream((sse, cancellationToken) => DatastarSse.PatchToastAsync(sse, kind, message, cancellationToken));

    public static Task ToastForAsync(SseClient sse, ExplorerRunOutcome outcome, CancellationToken cancellationToken) => outcome switch
    {
        ExplorerRunFailed failed => DatastarSse.PatchToastAsync(sse, "error", failed.Message, cancellationToken),
        ExplorerDocumentsView => Task.CompletedTask,
        ExplorerAggregateView => Task.CompletedTask,
        null => Task.CompletedTask,
    };

    public static string Describe(CollectionNotFound notFound) => $"Collection '{notFound.Name}' not found.";

    public static string Describe(DocumentNotFound notFound) => $"Document '{notFound.Id}' not found in '{notFound.Collection}'.";

    public static string Describe(UniqueConstraintFailure failure) => failure.Detail;

    public static string Describe(ForeignKeyFailure failure) => failure.Detail;

    public static string Describe(StorageFailure failure) => $"Storage error: {failure.Detail}";

    public static string InitialSignals(string projectId, string database, string collection, string docTemplate) =>
        WriteJson(
            writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("activeTab", "explorer");
                writer.WriteString("activeProjectId", projectId);
                writer.WriteString("expDb", database);
                writer.WriteString("expCol", collection);
                writer.WriteString("queryMode", ModeQuery);
                writer.WriteString("filterField", string.Empty);
                writer.WriteString("filterOp", nameof(FilterOperator.Eq));
                writer.WriteString("filterValue", string.Empty);
                writer.WriteString("includeRelations", string.Empty);
                writer.WriteString("sortField", string.Empty);
                writer.WriteString("sortDir", nameof(SortDirection.Asc));
                writer.WriteNumber("queryLimit", DefaultLimit);
                writer.WriteNumber("queryOffset", 0);
                writer.WriteString("searchQuery", string.Empty);
                writer.WriteString("aggGroupBy", string.Empty);
                writer.WriteString("aggFn", nameof(AggregateFunction.Count));
                writer.WriteString("aggField", string.Empty);
                writer.WriteString("aggAlias", DefaultAlias);
                writer.WriteString("docTemplate", docTemplate);
                writer.WriteString("docJson", docTemplate);
                writer.WriteString("editDocId", string.Empty);
                writer.WriteEndObject();
            },
            CompactOptions);

    public static string EditorResetSignals(JsonElement signals, bool resetOffset)
    {
        var template = WebSignals.GetRawString(signals, "docTemplate");
        var docJson = template.Length > 0 ? template : SchemalessTemplate;
        return WriteJson(
            writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("docJson", docJson);
                writer.WriteString("editDocId", string.Empty);
                if (resetOffset)
                {
                    writer.WriteNumber("queryOffset", 0);
                }

                writer.WriteEndObject();
            },
            CompactOptions);
    }

    public static string OffsetSignals(int offset) =>
        WriteJson(
            writer =>
            {
                writer.WriteStartObject();
                writer.WriteNumber("queryOffset", offset);
                writer.WriteEndObject();
            },
            CompactOptions);

    public static string PrettyData(IReadOnlyDictionary<string, JsonElement> data, IReadOnlyList<string> excluded)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(excluded);
        return WriteJson(
            writer =>
            {
                writer.WriteStartObject();
                foreach (var pair in data)
                {
                    if (excluded.Contains(pair.Key, StringComparer.Ordinal))
                    {
                        continue;
                    }

                    writer.WritePropertyName(pair.Key);
                    pair.Value.WriteTo(writer);
                }

                writer.WriteEndObject();
            },
            IndentedOptions);
    }

    public static string DocTemplate(CollectionDefinition collection)
    {
        ArgumentNullException.ThrowIfNull(collection);
        if (collection.Fields.Count == 0)
        {
            return SchemalessTemplate;
        }

        return WriteJson(
            writer =>
            {
                writer.WriteStartObject();
                foreach (var field in collection.Fields)
                {
                    writer.WritePropertyName(field.Name);
                    writer.WriteRawValue(SampleJson(field.Type));
                }

                writer.WriteEndObject();
            },
            IndentedOptions);
    }

    public static string RelationName(FieldDefinition field)
    {
        ArgumentNullException.ThrowIfNull(field);
        var name = field.Name;
        if (name.EndsWith("Id", StringComparison.Ordinal) && name.Length > 2)
        {
            return name[..^2];
        }

        if (name.EndsWith("_id", StringComparison.Ordinal) && name.Length > 3)
        {
            return name[..^3];
        }

        return name;
    }

    public static string[] RelationNames(CollectionDefinition collection)
    {
        ArgumentNullException.ThrowIfNull(collection);
        var names = new List<string>();
        foreach (var relation in collection.Relations)
        {
            AddDistinct(names, relation.Name);
        }

        foreach (var field in collection.Fields)
        {
            if (field.Type == FieldType.Ref)
            {
                AddDistinct(names, RelationName(field));
            }
        }

        return [.. names];
    }

    public static string[] SplitList(string raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        var names = new List<string>();
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            AddDistinct(names, part);
        }

        return [.. names];
    }

    public static string WriteJson(Action<Utf8JsonWriter> write, JsonWriterOptions options)
    {
        ArgumentNullException.ThrowIfNull(write);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, options))
        {
            write(writer);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void AddDistinct(List<string> names, string name)
    {
        if (name.Length > 0 && !names.Contains(name, StringComparer.Ordinal))
        {
            names.Add(name);
        }
    }

    private static JsonElement CloneRoot(JsonDocument document)
    {
        using (document)
        {
            return document.RootElement.Clone();
        }
    }

    private static async ValueTask<ExplorerScopeOutcome> AuthorizeAsync(
        RequestAuth auth,
        SystemStore systemStore,
        HttpContext context,
        ExplorerScopeRequest request,
        CancellationToken cancellationToken)
    {
        if (request.ProjectId.Length == 0)
        {
            return new ExplorerRejected("No project selected.");
        }

        var access = await auth.AuthorizeProjectAsync(context, request.ProjectId, cancellationToken);
        return access switch
        {
            AuthorizedProjectAccess granted => await ResolveDatabaseAsync(systemStore, granted.Project, request, cancellationToken),
            AccessDenied denied when denied.StatusCode == StatusCodes.Status401Unauthorized =>
                new ExplorerSignInRequired(denied.Error.Message),
            AccessDenied denied => new ExplorerRejected(denied.Error.Message),
            null => new ExplorerSignInRequired("Missing session."),
        };
    }

    private static async ValueTask<ExplorerScopeOutcome> ResolveDatabaseAsync(
        SystemStore systemStore,
        ProjectInfo project,
        ExplorerScopeRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Database.Length == 0)
        {
            return new ExplorerRejected("Select a database first.");
        }

        if (request.Collection.Length == 0)
        {
            return new ExplorerRejected("Select a collection first.");
        }

        var lookup = await systemStore.GetDatabaseByNameAsync(project.Id, request.Database, cancellationToken);
        return lookup switch
        {
            DatabaseInfo database => new ExplorerScope(
                project.Id,
                database.Name,
                SystemStore.ProjectDbKey(project.Id, database.Name),
                request.Collection),
            SystemNotFound notFound => new ExplorerRejected(notFound.Message),
            SystemStorageError storage => new ExplorerRejected(storage.Message),
            null => new ExplorerRejected($"Database '{request.Database}' not found."),
        };
    }

    private static ExplorerRunRequest BuildQuery(JsonElement signals)
    {
        var filter = BuildFilter(signals);
        return filter switch
        {
            FilterNode node => ComposeQuery(signals, node),
            ExplorerNoFilter => ComposeQuery(signals, null),
            ExplorerInputInvalid invalid => invalid,
            null => ComposeQuery(signals, null),
        };
    }

    private static QueryRequest ComposeQuery(JsonElement signals, FilterNode? filter)
    {
        var includeNames = SplitList(WebSignals.GetString(signals, "includeRelations"));
        var include = includeNames.Length == 0 ? null : includeNames.Select(name => new IncludeSpec(name)).ToArray();
        return new QueryRequest(
            Where: filter,
            Sort: BuildSort(signals),
            Include: include,
            Limit: WebSignals.GetInt(signals, "queryLimit", DefaultLimit),
            Offset: WebSignals.GetInt(signals, "queryOffset", 0));
    }

    private static SortSpec[]? BuildSort(JsonElement signals)
    {
        var field = WebSignals.GetString(signals, "sortField");
        if (field.Length == 0)
        {
            return null;
        }

        var direction = WebSignals.GetString(signals, "sortDir") == nameof(SortDirection.Desc) ? SortDirection.Desc : SortDirection.Asc;
        return [new SortSpec(field, direction)];
    }

    private static ExplorerFilterOutcome BuildFilter(JsonElement signals)
    {
        var field = WebSignals.GetString(signals, "filterField");
        if (field.Length == 0)
        {
            return new ExplorerNoFilter();
        }

        var rawOp = WebSignals.GetString(signals, "filterOp");
        if (!Enum.TryParse<FilterOperator>(rawOp, ignoreCase: false, out var op) || !IsComparisonOperator(op))
        {
            return new ExplorerInputInvalid($"Unsupported filter operator '{rawOp}'.");
        }

        return new FilterNode(op, field, ParseFilterValue(op, WebSignals.GetString(signals, "filterValue")));
    }

    private static bool IsComparisonOperator(FilterOperator op) => op is FilterOperator.Eq
        or FilterOperator.Neq
        or FilterOperator.Gt
        or FilterOperator.Gte
        or FilterOperator.Lt
        or FilterOperator.Lte
        or FilterOperator.Contains
        or FilterOperator.StartsWith
        or FilterOperator.EndsWith
        or FilterOperator.IsNull;

    private static JsonElement? ParseFilterValue(FilterOperator op, string raw)
    {
        if (op == FilterOperator.IsNull)
        {
            return null;
        }

        if (op is FilterOperator.Contains or FilterOperator.StartsWith or FilterOperator.EndsWith || raw.Length == 0)
        {
            return StringElement(raw);
        }

        var parsed = WebSignals.ParseElement(raw);
        return parsed switch
        {
            JsonElement { ValueKind: JsonValueKind.True or JsonValueKind.False or JsonValueKind.Number or JsonValueKind.String } scalar
                => scalar,
            JsonElement => StringElement(raw),
            InvalidSignalPayload => StringElement(raw),
            null => StringElement(raw),
        };
    }

    private static JsonElement StringElement(string value) =>
        JsonSerializer.SerializeToElement(value, EngineJsonContext.Default.String);

    private static ExplorerRunRequest BuildAggregate(JsonElement signals)
    {
        var rawFunction = WebSignals.GetString(signals, "aggFn");
        if (!Enum.TryParse<AggregateFunction>(rawFunction, ignoreCase: false, out var function) || !Enum.IsDefined(function))
        {
            return new ExplorerInputInvalid($"Unsupported aggregate function '{rawFunction}'.");
        }

        var field = WebSignals.GetString(signals, "aggField");
        if (function != AggregateFunction.Count && field.Length == 0)
        {
            return new ExplorerInputInvalid($"Aggregate {rawFunction} requires a field.");
        }

        var alias = WebSignals.GetString(signals, "aggAlias");
        var groupBy = SplitList(WebSignals.GetString(signals, "aggGroupBy"));
        return new AggregateRequest(
            GroupBy: groupBy.Length == 0 ? null : groupBy,
            Metrics: [new AggregateMetric(alias.Length == 0 ? DefaultAlias : alias, function, field.Length == 0 ? null : field)]);
    }

    private static async ValueTask<ExplorerRunOutcome> RunQueryAsync(
        DocumentEngine engine,
        ExplorerScope scope,
        QueryRequest query,
        long started,
        CancellationToken cancellationToken)
    {
        var outcome = await engine.QueryAsync(scope.EngineKey, scope.Collection, query, cancellationToken);
        var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        string[] included = query.Include is { } include
            ? [.. include.Select(spec => spec.As is { Length: > 0 } alias ? alias : spec.Relation)]
            : [];
        return outcome switch
        {
            QueryResponse response => new ExplorerDocumentsView(ModeQuery, response, included, elapsed),
            CollectionNotFound notFound => new ExplorerRunFailed(Describe(notFound)),
            EngineValidationFailure validation => new ExplorerRunFailed(validation.Message),
            StorageFailure storage => new ExplorerRunFailed(Describe(storage)),
            null => new ExplorerRunFailed("The query returned no result."),
        };
    }

    private static async ValueTask<ExplorerRunOutcome> RunSearchAsync(
        DocumentEngine engine,
        ExplorerScope scope,
        SearchRequest search,
        long started,
        CancellationToken cancellationToken)
    {
        var outcome = await engine.SearchAsync(scope.EngineKey, scope.Collection, search, cancellationToken);
        var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        return outcome switch
        {
            QueryResponse response => new ExplorerDocumentsView(ModeSearch, response, [], elapsed),
            CollectionNotFound notFound => new ExplorerRunFailed(Describe(notFound)),
            EngineValidationFailure validation => new ExplorerRunFailed(validation.Message),
            StorageFailure storage => new ExplorerRunFailed(Describe(storage)),
            null => new ExplorerRunFailed("The search returned no result."),
        };
    }

    private static async ValueTask<ExplorerRunOutcome> RunAggregateAsync(
        DocumentEngine engine,
        ExplorerScope scope,
        AggregateRequest aggregate,
        long started,
        CancellationToken cancellationToken)
    {
        var outcome = await engine.AggregateAsync(scope.EngineKey, scope.Collection, aggregate, cancellationToken);
        var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        return outcome switch
        {
            AggregateResponse response => new ExplorerAggregateView(response, elapsed),
            CollectionNotFound notFound => new ExplorerRunFailed(Describe(notFound)),
            EngineValidationFailure validation => new ExplorerRunFailed(validation.Message),
            StorageFailure storage => new ExplorerRunFailed(Describe(storage)),
            null => new ExplorerRunFailed("The aggregation returned no result."),
        };
    }

    private static string SampleJson(FieldType type) => type switch
    {
        FieldType.Text => "\"\"",
        FieldType.Whole => "0",
        FieldType.Real => "0.0",
        FieldType.Bool => "false",
        FieldType.DateTime => "\"2026-01-01T00:00:00Z\"",
        FieldType.Json => "{}",
        FieldType.Ref => "\"\"",
        _ => throw new UnreachableException(),
    };
}
