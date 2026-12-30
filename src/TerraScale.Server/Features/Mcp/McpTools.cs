using System.Text.Json;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Mcp;

internal sealed class McpTools(McpCatalog catalog, McpPipeline pipeline, RequestAuth auth, ServerConfig config, SystemStore store, PlatformProductAccess products, AppsMcpTools apps)
{
    public async Task<McpResult> CallAsync(HttpContext context, string name, JsonElement args)
    {
        if (AppsMcpDefinitions.IsAppTool(name))
        {
            return await apps.CallAsync(context, name, args);
        }

        if (!McpDefinitions.Valid(name, args))
        {
            return new McpInvalid("Unknown tool or invalid arguments. Check tools/list for the input schema.");
        }
        if (name == "guide")
        {
            return McpGuides.Read(args.Text("topic"));
        }
        if (name == "login" && args.Text("method") is "info" or "browser")
        {
            var origin = config.PublicUrl.TrimEnd('/');
            return new McpSuccess(new
            {
                discovery = origin + "/.well-known/openid-configuration",
                authorize = origin + "/oauth/authorize",
                tokenEndpoint = origin + "/oauth/token",
                instructions = "Use the browser authorization code flow with PKCE S256 and a registered redirect URI. For backend access open your project in the console, create a least-privilege API key under API keys and send Authorization: Bearer <key>.",
            });
        }
        if (name == "sign_out" && !RequestAuth.TryExtractBearerTokenWithPrefix(context, "ts_sess_", out _))
        {
            return new McpSuccess(new { signedOut = false, message = "No bearer session. Manage project API keys with listApiKeys and revokeApiKey from a signed-in session." });
        }
        var client = new McpClient(context, catalog, pipeline);
        switch (name)
        {
            case "search_tools":
                return (await catalog.GetAsync()).Search(args);
            case "describe_tool":
                return (await catalog.GetAsync()).Describe(args);
            case "execute":
                if (args.Text("name") is not { } key || (await catalog.GetAsync()).Find(key) is not { } op
                    || args.Field("arguments").ValueKind is not (JsonValueKind.Object or JsonValueKind.Undefined))
                {
                    return new McpInvalid("Supply a catalog operation name and an arguments object.");
                }
                var identity = await auth.ResolveCallerAsync(context, context.RequestAborted);
                var response = await pipeline.SendAsync(context, op, args.Field("arguments"), args, identity is AuthenticatedApiKey scoped ? scoped.ProjectId : null);
                return response.Ok ? new McpSuccess(response) : new McpFailure(response);
            case "login":
                return await LoginAsync(client, args);
            case "sign_out":
                var logout = await client.SendAsync("logout", new { });
                return logout.Ok ? new McpSuccess(new { signedOut = true }) : new McpFailure(logout);
            case "me":
            case "inspect":
            case "use_context":
                var caller = await auth.ResolveCallerAsync(context, context.RequestAborted);
                var project = args.Text("project_id") ?? context.Request.Headers[McpPipeline.ProjectHeader].FirstOrDefault()
                    ?? (caller is AuthenticatedApiKey api ? api.ProjectId : null);
                var database = args.Text("database") ?? context.Request.Headers[McpPipeline.DatabaseHeader].FirstOrDefault();
                if (name == "me")
                {
                    return caller switch
                    {
                        UnauthorizedCaller => new McpSuccess(new { authenticated = false, authType = "anonymous", projectId = project, database, context = new { projectId = project, database }, message = "Call login with method info for sign-in options or send a bearer token." }),
                        AuthenticatedApiKey keyCaller => new McpSuccess(new { authenticated = true, authType = "api_key", keyCaller.KeyId, keyCaller.ProjectId, scopes = await products.ShownScopesAsync(keyCaller, context.RequestAborted), database, context = new { projectId = project, database } }),
                        AuthenticatedUser => await client.ProjectsAsync(true, project, database),
                    };
                }
                if (caller is UnauthorizedCaller)
                {
                    return new McpFailure(new { message = "Call login or send a bearer token." });
                }
                if (project is null)
                {
                    return name == "inspect" && database is null && args.Text("collection") is null
                        ? await client.ProjectsAsync(false, null, null)
                        : new McpInvalid("Select a project with project_id or X-TerraScale-Project.");
                }
                var scopedProject = caller is AuthenticatedApiKey principal && principal.ProjectId == project
                    && (principal.Scopes & (ApiKeyScopes.DbRead | ApiKeyScopes.MetricsRead)) != ApiKeyScopes.None
                    && RequestAuth.TryExtractBearerTokenSpan(context, out _) && store.TryGetCachedProject(project, out var cached)
                    ? cached : null;
                return await client.InspectAsync(project, database, args.Text("collection"), name == "use_context", caller is AuthenticatedApiKey, scopedProject);
            default:
                return new McpInvalid("Unknown tool.");
        }
    }

    private static async Task<McpResult> LoginAsync(McpClient client, JsonElement args)
    {
        var email = args.Text("email");
        var code = args.Text("code");
        McpResponse result;
        if (args.Text("challenge_token") is { } challengeToken && code is not null)
        {
            result = await client.SendAsync("mfaChallenge", new { challengeToken, code });
        }
        else if (email is not null && args.Text("method") == "email_code")
        {
            result = await client.SendAsync(code is null ? "requestLoginCode" : "verifyLoginCode", new { email, code });
        }
        else if (email is not null && args.Text("password") is { } password && args.Text("method") is null or "password")
        {
            result = await client.SendAsync("login", new { email, password });
        }
        else
        {
            return new McpInvalid("Send email and password, method email_code and email, or challenge_token and code.");
        }
        if (!result.Ok)
        {
            return new McpFailure(result);
        }
        return result.Data.Text("token") is { } token
            ? new McpSuccess(new { authenticated = true, token, user = result.Data.Field("user"), headers = new { Authorization = $"Bearer {token}" } })
            : new McpSuccess(result.Data);
    }
}

internal readonly struct McpClient(HttpContext context, McpCatalog catalog, McpPipeline pipeline)
{
    public async Task<McpResponse> SendAsync(string name, object args) =>
        await pipeline.SendAsync(context, (await catalog.GetAsync()).Find(name)!, JsonSerializer.SerializeToElement(args, ServerJson.Options));

    private const int MaxListed = 200;
    private const int MaxDetailed = 25;

    private async Task<(McpResponse Response, bool More)> ListAsync(string name, string? projectId = null)
    {
        var items = new List<JsonElement>();
        string? cursor = null;
        do
        {
            var page = await SendAsync(name, new { projectId, cursor, limit = 100 });
            if (!page.Ok)
            {
                return (page, false);
            }
            items.AddRange(page.Data.Field("items").EnumerateArray());
            cursor = page.Data.Text("nextCursor");
        } while (cursor is not null && items.Count < MaxListed);
        return (new(name, 200, JsonSerializer.SerializeToUtf8Bytes(items.Take(MaxListed), ServerJson.Options)), cursor is not null || items.Count > MaxListed);
    }

    public async Task<McpResult> ProjectsAsync(bool identity, string? projectId, string? database)
    {
        var (list, more) = await ListAsync("listProjects");
        if (!list.Ok)
        {
            return new McpFailure(list);
        }
        var projects = new List<object>();
        foreach (var item in list.Data.EnumerateArray())
        {
            var id = item.Text("id");
            int? databaseCount = null;
            bool? moreDatabases = null;
            if (!identity && projects.Count < MaxDetailed)
            {
                var (dbs, truncated) = await ListAsync("listProjectDatabases", id);
                if (!dbs.Ok)
                {
                    return new McpFailure(dbs);
                }
                databaseCount = dbs.Data.GetArrayLength();
                moreDatabases = truncated ? true : null;
            }
            projects.Add(new { id, name = item.Text("name"), role = item.Text("role"), databaseCount, moreDatabases });
        }
        bool? moreProjects = more ? true : null;
        if (!identity)
        {
            return new McpSuccess(new { projects, moreProjects });
        }
        var profile = await SendAsync("me", new { });
        return profile.Ok ? new McpSuccess(new { authenticated = true, authType = "user", user = profile.Data, projectId, database, context = new { projectId, database }, projects }) : new McpFailure(profile);
    }

    public async Task<McpResult> InspectAsync(string projectId, string? database, string? collection, bool useContext, bool apiKey, ProjectInfo? scopedProject)
    {
        if (collection is not null && database is null)
        {
            return new McpInvalid("Select a database for this collection.");
        }
        object project;
        if (scopedProject is not null)
        {
            project = scopedProject;
        }
        else if (apiKey)
        {
            var (projects, _) = await ListAsync("listProjects");
            if (!projects.Ok)
            {
                return new McpFailure(projects);
            }
            var match = projects.Data.EnumerateArray().FirstOrDefault(p => p.Text("id") == projectId);
            if (match.ValueKind == JsonValueKind.Undefined)
            {
                return new McpFailure(new { message = "API key does not have access to this project." });
            }
            project = match;
        }
        else
        {
            var result = await SendAsync("getProject", new { projectId });
            if (!result.Ok)
            {
                return new McpFailure(result);
            }
            project = result.Data;
        }

        var headers = new Dictionary<string, string> { [McpPipeline.ProjectHeader] = projectId };
        if (database is null)
        {
            if (useContext)
            {
                return new McpSuccess(new { project, headers });
            }
            var (list, more) = await ListAsync("listProjectDatabases", projectId);
            if (!list.Ok)
            {
                return new McpFailure(list);
            }
            var databases = new List<JsonElement>();
            foreach (var item in list.Data.EnumerateArray())
            {
                if (databases.Count >= MaxDetailed)
                {
                    databases.Add(item);
                    continue;
                }
                var detail = await SendAsync("getProjectDatabase", new { projectId, database = item.Text("name") });
                if (!detail.Ok)
                {
                    return new McpFailure(detail);
                }
                databases.Add(detail.Data);
            }
            bool? moreDatabases = more ? true : null;
            return new McpSuccess(new { project, databases, moreDatabases });
        }
        var db = await SendAsync("getProjectDatabase", new { projectId, database });
        if (!db.Ok)
        {
            return new McpFailure(db);
        }
        if (useContext)
        {
            headers[McpPipeline.DatabaseHeader] = database;
            return new McpSuccess(new { project, database = db.Data, headers });
        }
        if (collection is not null)
        {
            var definition = await SendAsync("getProjectCollection", new { projectId, database, collection });
            return definition.Ok ? new McpSuccess(new { project, database = db.Data, collection = definition.Data }) : new McpFailure(definition);
        }
        var resultList = await SendAsync("listProjectCollections", new { projectId, database });
        if (!resultList.Ok)
        {
            return new McpFailure(resultList);
        }
        var collections = resultList.Data.Field("items").EnumerateArray().Select(item => new
        {
            name = item.Text("name"), mode = item.Field("mode"), fieldCount = Count(item.Field("fields")), indexCount = Count(item.Field("indexes")),
        });
        return new McpSuccess(new { project, database = db.Data, collections });
    }

    private static int Count(JsonElement items) => items.ValueKind == JsonValueKind.Array ? items.GetArrayLength() : 0;
}
