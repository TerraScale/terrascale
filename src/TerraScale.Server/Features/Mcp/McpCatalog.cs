using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;
using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Mcp;

internal sealed class McpCatalog(IServiceScopeFactory scopes)
{
    private readonly Lock gate = new();
    private Task<McpIndex>? index;

    public Task<McpIndex> GetAsync()
    {
        if (Volatile.Read(ref index) is { IsFaulted: false, IsCanceled: false } ready)
        {
            return ready;
        }
        lock (gate)
        {
            if (index is null or { IsFaulted: true } or { IsCanceled: true })
            {
                index = BuildAsync(scopes);
            }
            return index;
        }
    }

    private static async Task<McpIndex> BuildAsync(IServiceScopeFactory scopes)
    {
        await using var scope = scopes.CreateAsyncScope();
        var provider = scope.ServiceProvider.GetRequiredKeyedService<IOpenApiDocumentProvider>("terrascale");
        var document = await provider.GetOpenApiDocumentAsync(CancellationToken.None);
        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        document.SerializeAs(OpenApiSpecVersion.OpenApi3_1, new OpenApiJsonWriter(writer));
        var root = JsonElement.Parse(writer.ToString());
        var schemas = root.Field("components").Field("schemas");
        var operations = new Dictionary<string, McpOperation>(StringComparer.Ordinal);
        foreach (var path in root.Field("paths").EnumerateObject())
        {
            if (!path.Name.StartsWith('/') || path.Name.StartsWith("/mcp", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            foreach (var entry in path.Value.EnumerateObject())
            {
                if (entry.Value.Text("operationId") is { } name)
                {
                    operations.Add(name, new(name, path.Name, entry.Name.ToUpperInvariant(), entry.Value, schemas));
                }
            }
        }
        return new McpIndex(operations);
    }
}

internal sealed class McpIndex
{
    private readonly record struct SearchKey(string Query, string? Category, string? Access, int Limit);
    private sealed record SearchEntry(SearchKey Key, McpPayload Payload);
    private sealed record Description(JsonElement Tool, McpPayload Single);

    private readonly FrozenDictionary<string, McpOperation> operations;
    private readonly FrozenDictionary<string, Description> descriptions;
    private readonly string[] categories;
    private readonly SearchEntry?[] searches = new SearchEntry[128];

    public McpIndex(Dictionary<string, McpOperation> catalog)
    {
        operations = catalog.ToFrozenDictionary(StringComparer.Ordinal);
        categories = [.. catalog.Values.Select(o => o.Category).Distinct().Order(StringComparer.Ordinal)];
        descriptions = catalog.Values.ToFrozenDictionary(op => op.Name, op =>
        {
            var tool = JsonSerializer.SerializeToElement(op.Describe(catalog.Values), ServerJson.Options);
            return new Description(tool, McpPayload.Tool(new { tools = new[] { tool } }));
        }, StringComparer.Ordinal);
    }

    public McpOperation? Find(string name) => operations.GetValueOrDefault(name);

    public McpOperation? FindRoute(string method, string path) =>
        operations.Values.FirstOrDefault(o =>
            o.Method.Equals(method, StringComparison.OrdinalIgnoreCase)
            && o.Path.Equals(path, StringComparison.OrdinalIgnoreCase));

    public McpResult Search(JsonElement args)
    {
        var limit = 10;
        var count = args.Field("limit");
        var access = args.Text("access");
        if ((count.ValueKind != JsonValueKind.Undefined && (count.ValueKind != JsonValueKind.Number || !count.TryGetInt32(out limit) || limit < 1))
            || access is not (null or "read" or "write" or "admin"))
        {
            return new McpInvalid("Use a positive integer limit and read, write or admin access.");
        }

        var query = args.Text("query") ?? "";
        if (query.Length > 256)
        {
            return new McpInvalid("Use a search query up to 256 characters.");
        }
        var category = args.Text("category");
        limit = Math.Min(limit, 25);
        var key = new SearchKey(query, category, access, limit);
        ref var slot = ref searches[(uint)key.GetHashCode() % searches.Length];
        if (Volatile.Read(ref slot) is { } cached && cached.Key == key)
        {
            return cached.Payload;
        }

        var terms = McpSearchTerms.Parse(query);
        var compact = McpSearchTerms.Compact(query);
        var matches = operations.Values
            .Where(o => (access is null || o.Access == access) && (category is null || o.Category.Equals(category, StringComparison.OrdinalIgnoreCase)))
            .Select(o => (op: o, score: o.Score(terms, compact)))
            .Where(hit => hit.score > 0)
            .OrderByDescending(hit => hit.score)
            .ThenBy(hit => hit.op.Name, StringComparer.Ordinal)
            .ToArray();
        var result = McpPayload.Tool(new
        {
            total = matches.Length,
            categories,
            tools = matches.Take(limit).Select(hit => new
            {
                hit.op.Name, hit.op.Category, hit.op.Summary, hit.op.Access, hit.op.Method, hit.op.Path, hit.score,
            }),
        });
        if (category is not { Length: > 256 })
        {
            Volatile.Write(ref slot, new SearchEntry(key, result));
        }
        return result;
    }

    public McpResult Describe(JsonElement args)
    {
        var names = args.Field("names");
        var name = args.Text("name");
        if (name is not null && names.ValueKind == JsonValueKind.Undefined)
        {
            return descriptions.TryGetValue(name, out var description) ? description.Single : Unknown(name);
        }
        if (name is not null || names.ValueKind != JsonValueKind.Array || names.GetArrayLength() is < 1 or > 5)
        {
            return new McpInvalid("Supply name or one to five names.");
        }
        var tools = new JsonElement[names.GetArrayLength()];
        var index = 0;
        foreach (var item in names.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                return new McpInvalid("Each name must be a string.");
            }
            var key = item.GetString()!;
            if (!descriptions.TryGetValue(key, out var description))
            {
                return Unknown(key);
            }
            tools[index++] = description.Tool;
        }
        return new McpSuccess(new { tools });
    }

    private static McpFailure Unknown(string name) => new(new { message = "Unknown operation. Use search_tools.", name });
}

internal sealed class McpOperation
{
    public string Name { get; }
    public string Path { get; }
    public string Method { get; }
    public string Category { get; }
    public string Summary { get; }
    public string Access { get; }
    private JsonElement[] PathParams { get; }
    private JsonElement[] QueryParams { get; }
    public string[] PathNames { get; }
    public string[] QueryNames { get; }
    public string ContentType { get; }
    private readonly string description;
    private readonly string guidance;
    private readonly JsonElement schema;
    private readonly JsonElement schemas;

    public McpOperation(string name, string path, string method, JsonElement api, JsonElement schemas)
    {
        Name = name;
        Path = path;
        Method = method;
        this.schemas = schemas;
        Category = api.Field("tags")[0].GetString()!;
        Summary = api.Text("summary")!;
        description = api.Text("description")!;
        var parameters = api.Field("parameters");
        JsonElement[] all = parameters.ValueKind == JsonValueKind.Array ? [.. parameters.EnumerateArray()] : [];
        PathParams = [.. all.Where(p => p.Text("in") == "path")];
        QueryParams = [.. all.Where(p => p.Text("in") == "query")];
        PathNames = [.. PathParams.Select(p => p.Text("name")!)];
        QueryNames = [.. QueryParams.Select(p => p.Text("name")!)];
        var content = api.Field("requestBody").Field("content");
        ContentType = content.ValueKind == JsonValueKind.Object ? content.EnumerateObject().First().Name
            : path.EndsWith("/objects/{key}", StringComparison.Ordinal) ? "application/octet-stream" : "application/json";
        schema = content.Field(ContentType).Field("schema");
        if (schema.Text("$ref") is { } reference)
        {
            schema = schemas.Field(reference.Split('/')[^1]);
        }
        var relative = ProjectAccessPolicy.Relative(path.Replace("/objects/{key}", "/objects/{*key}", StringComparison.Ordinal));
        var rule = ProjectAccessPolicy.Table.FirstOrDefault(r => r.Route == relative && r.Method == method);
        Access = rule.MinimumRole >= ProjectRole.Admin || rule.KeyScope is ApiKeyScopes.DbAdmin or ApiKeyScopes.FilesAdmin ? "admin"
            : method is "GET" or "HEAD" || rule.KeyScope == ApiKeyScopes.DbRead ? "read" : "write";
        var instructions = new List<string>();
        if (relative is not null)
        {
            instructions.Add(path.StartsWith("/projects/", StringComparison.Ordinal)
                ? "Use this project-scoped route with an explicit project ID or the project header."
                : "This short route infers the project from an API key. For user sessions select the project-scoped operation.");
            if (rule.MinimumRole != ProjectRole.None)
            {
                instructions.Add($"Minimum role: {ProjectRoles.Name(rule.MinimumRole)}. " + (rule.SessionOnly ? "User session required." : $"API key scope: {ApiKeyScopePolicy.Describe(rule.KeyScope)}."));
            }
        }
        if (path.Contains("/databases/", StringComparison.Ordinal))
        {
            instructions.Add("Pass the latest write bookmark to subsequent reads for causal consistency.");
            if (Access == "read")
            {
                instructions.Add("Use SDK read-token caching for repeated GETs or bypass_cache for fresh reads.");
            }
        }
        if (Category == "Documents")
        {
            instructions.Add("For filters use where: {status:'open', score:{$gte:10}}. Supply arrays for JSON sort/select and comma-separated fields in GET queries.");
        }
        if (method is not ("GET" or "HEAD") && Access != "read")
        {
            instructions.Add("Check the target first. For idempotent retries use stable resource IDs where supported and verify state before repeating a mutation.");
        }
        guidance = string.Join(' ', instructions);
    }

    public bool HasBodyField(string field) => schema.Field("properties").Field(field).ValueKind != JsonValueKind.Undefined;

    public bool Matches(Endpoint? endpoint) =>
        endpoint is RouteEndpoint { RoutePattern.RawText: { } route }
        && route.Replace("{*", "{", StringComparison.Ordinal) == Path
        && endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods.Contains(Method) == true;

    public int Score(string[][] terms, string compact)
    {
        if (terms.Length == 0)
        {
            return Name is "listProjects" or "listDatabases" or "listCollections" or "getDocument" or "queryDocuments" or "createDocument" ? 10 : 1;
        }
        var matched = 0;
        var score = 0;
        foreach (var variants in terms)
        {
            var best = 0;
            foreach (var word in variants)
            {
                best = Math.Max(best, Name.Equals(word, StringComparison.OrdinalIgnoreCase) ? 100
                    : Name.Contains(word, StringComparison.OrdinalIgnoreCase) ? 20
                    : Summary.Contains(word, StringComparison.OrdinalIgnoreCase) ? 14
                    : Category.Contains(word, StringComparison.OrdinalIgnoreCase) ? 10
                    : Path.Contains(word, StringComparison.OrdinalIgnoreCase) ? 6
                    : description.Contains(word, StringComparison.OrdinalIgnoreCase) ? 3
                    : guidance.Contains(word, StringComparison.OrdinalIgnoreCase) ? 1 : 0);
            }
            if (best > 0)
            {
                matched++;
                score += best;
            }
        }
        return matched == 0 || matched * 2 < terms.Length ? 0
            : matched * 1000 + score + (Name.Equals(compact, StringComparison.OrdinalIgnoreCase) ? 500 : 0);
    }

    public object Describe(IEnumerable<McpOperation> all)
    {
        var path = PathParams.Select(p => p.Text("name")!).Where(key => key is not ("projectId" or "database")).ToDictionary(key => key, key => key switch
        {
            "collection" => "notes",
            "id" => "note1",
            "bucket" => "uploads",
            "key" => "docs/readme.txt",
            "field" => "title",
            var other => $"<{other}>",
        }, StringComparer.Ordinal);
        var example = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (path.Count > 0)
        {
            example["path"] = path;
        }
        var query = QueryParams.Where(p => p.Field("required").ValueKind == JsonValueKind.True)
            .ToDictionary(p => p.Text("name")!, p => McpSchema.Example(p.Field("schema"), schemas, p.Text("name")), StringComparer.Ordinal);
        if (query.Count > 0)
        {
            example["query"] = query;
        }
        if (schema.ValueKind != JsonValueKind.Undefined)
        {
            example["body"] = McpSchema.Example(schema, schemas);
        }
        if (Method == "POST" && Path.EndsWith("/documents", StringComparison.Ordinal))
        {
            example["body"] = new { id = "note1", title = "First note" };
        }
        if (Method == "PUT" && ContentType == "application/octet-stream")
        {
            example["body"] = "Hello";
        }
        var defaults = PathNames.Contains("projectId") || PathNames.Contains("database")
            ? "projectId and database default to the project and database headers or the API key project, so pass them only to override."
            : null;
        return new
        {
            Name, Category, Access, Method, Path, Summary, description, bestWayToUse = guidance.Length > 0 ? guidance : description, defaults,
            PathParams, QueryParams, requestBodySchema = schema.ValueKind == JsonValueKind.Undefined ? JsonElement.Parse("null") : McpSchema.Inline(schema, schemas),
            exampleExecute = new { name = Name, arguments = example },
            relatedTools = all.Where(o => o != this && o.Category == Category)
                .OrderByDescending(o => o.Path == Path || (ProjectAccessPolicy.Relative(Path) is { } route && route == ProjectAccessPolicy.Relative(o.Path) && Method == o.Method))
                .Select(o => o.Name).Take(5),
        };
    }
}
