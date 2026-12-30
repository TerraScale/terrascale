using System.Collections.Frozen;
using System.Text.Json;
using TerraScale.Server.Features.Live;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Mcp;

internal static class McpExtensions
{
    public static IServiceCollection AddTerraScaleMcp(this IServiceCollection services) =>
        services.AddSingleton<McpPipeline>().AddSingleton<McpCatalog>().AddSingleton<AppsMcpDispatch>().AddSingleton<AppsMcpTools>().AddSingleton<McpTools>();

    public static void UseTerraScaleMcp(this WebApplication app)
    {
        app.UseWhen(static context => IsDirect(context), static direct => direct.UseMiddleware<BodyLoginMiddleware>());
        app.Use(static (context, next) => IsDirect(context) && context.GetEndpoint()?.RequestDelegate is { } handle ? handle(context) : next(context));
    }

    private static bool IsDirect(HttpContext context) =>
        context.GetEndpoint() is RouteEndpoint { RoutePattern.RawText: "/mcp" }
        && !context.Request.Headers.ContainsKey(ReplicationBookmarkMiddleware.BookmarkHeader)
        && !context.Request.Headers.ContainsKey(LiveWriterMiddleware.StreamHeader);

    public static void MapTerraScaleMcp(this WebApplication app)
    {
        var pipeline = app.Services.GetRequiredService<McpPipeline>();
        app.Use(next =>
        {
            pipeline.Dispatch = next;
            return next;
        });
        var tools = app.Services.GetRequiredService<McpTools>();
        app.MapMethods("/mcp", ["GET", "DELETE", "POST"], (HttpContext context) => HandleAsync(context, tools)).ExcludeFromDescription();
    }

    public static IApplicationBuilder UseMcpOperationGuard(this IApplicationBuilder app) =>
        app.Use(static (context, next) =>
        {
            if (context.Features.Get<McpOperation>() is { } operation && !operation.Matches(context.GetEndpoint()))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return Task.CompletedTask;
            }

            return next(context);
        });

    private const string VersionHeader = "MCP-Protocol-Version";
    private const string Instructions = "Send your bearer token and optional X-TerraScale-Project and X-TerraScale-Database on each request. Start with me or guide. Find operations with search_tools, check describe_tool, then execute.";
    private static readonly string[] Versions = ["2026-07-28", "2025-11-25", "2025-06-18", "2025-03-26"];
    private static readonly object ServerInfo = new { name = "terrascale", version = "2.0.0" };
    private static readonly object Capabilities = new { tools = new { listChanged = false }, resources = new { subscribe = false, listChanged = false } };

    private static readonly McpPayload Discovery = McpPayload.Create(new { protocolVersions = Versions, serverInfo = ServerInfo, capabilities = Capabilities, instructions = Instructions });
    private static readonly McpPayload Ping = new("{}"u8.ToArray());
    private static readonly McpPayload ToolList = McpPayload.Create(new { tools = McpDefinitions.All.Concat(AppsMcpDefinitions.All).ToArray() });
    private static readonly FrozenDictionary<string, McpPayload> Initialize = Versions.ToFrozenDictionary(
        version => version,
        version => McpPayload.Create(new { protocolVersion = version, capabilities = Capabilities, serverInfo = ServerInfo, instructions = Instructions }),
        StringComparer.Ordinal);

    private static async Task HandleAsync(HttpContext context, McpTools tools)
    {
        var request = context.Request;
        var headers = request.Headers;
        var version = headers.TryGetValue(VersionHeader, out var header) ? header.ToString() : null;
        var response = context.Response;
        response.Headers.CacheControl = "no-store";
        var supported = version is not null && Initialize.ContainsKey(version);
        response.Headers[VersionHeader] = supported ? version : Versions[0];
        if (!HttpMethods.IsPost(request.Method))
        {
            response.Headers.Allow = "POST";
            response.StatusCode = 405;
            return;
        }
        if (version is not null && !supported)
        {
            McpJson.Write(response, default, new McpError(-32600, "Unsupported MCP-Protocol-Version"));
            return;
        }

        var reader = request.BodyReader;
        if (reader.TryRead(out var read))
        {
            if (read.IsCompleted && !read.IsCanceled && read.Buffer.IsSingleSegment)
            {
                try
                {
                    var body = read.Buffer.First;
                    JsonDocument parsed;
                    try
                    {
                        parsed = JsonDocument.Parse(body.Span.StartsWith("\uFEFF"u8) ? body[3..] : body);
                    }
                    catch (JsonException)
                    {
                        McpJson.Write(response, default, new McpError(-32700, "Parse error"));
                        return;
                    }
                    using (parsed)
                    {
                        await DispatchAsync(context, parsed.RootElement, version, tools);
                    }
                }
                finally
                {
                    reader.AdvanceTo(read.Buffer.End);
                }
                return;
            }
            reader.AdvanceTo(read.Buffer.Start);
        }

        JsonDocument document;
        try
        {
            document = await JsonDocument.ParseAsync(request.Body, cancellationToken: context.RequestAborted);
        }
        catch (JsonException)
        {
            McpJson.Write(response, default, new McpError(-32700, "Parse error"));
            return;
        }

        using (document)
        {
            await DispatchAsync(context, document.RootElement, version, tools);
        }
    }

    private static async Task DispatchAsync(HttpContext context, JsonElement rpc, string? version, McpTools tools)
    {
        var headers = context.Request.Headers;
        var response = context.Response;
        var id = rpc.Field("id");
        var args = rpc.Field("params");
        var method = rpc.Text("method");
        var name = args.Text("name");
        var meta = args.Field("_meta").Field("io.modelcontextprotocol/protocolVersion");
        if (rpc.Text("jsonrpc") != "2.0" || string.IsNullOrEmpty(method)
            || args.ValueKind is not (JsonValueKind.Object or JsonValueKind.Undefined)
            || id.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.Undefined)
            || (id.ValueKind == JsonValueKind.Undefined && !method.StartsWith("notifications/", StringComparison.Ordinal)))
        {
            McpJson.Write(response, default, new McpError(-32600, "Invalid Request"));
            return;
        }

        if ((headers.TryGetValue("Mcp-Method", out var m) && m.ToString() != method)
            || (headers.TryGetValue("Mcp-Name", out var n) && (method != "tools/call" || n.ToString() != name))
            || (version is not null && meta.ValueKind != JsonValueKind.Undefined && meta.ToString() != version))
        {
            McpJson.Write(response, id, new McpError(-32020, "HeaderMismatch"));
            return;
        }
        version ??= meta.ValueKind == JsonValueKind.String ? meta.GetString() : null;
        if (version is not null && !Versions.Contains(version))
        {
            McpJson.Write(response, id, new McpError(-32600, "Unsupported protocol version"));
            return;
        }
        if (version is null && method == "initialize" && args.Text("protocolVersion") is { } requested && Versions.Contains(requested))
        {
            version = requested;
        }
        version ??= Versions[0];
        context.Response.Headers[VersionHeader] = version;
        if (id.ValueKind == JsonValueKind.Undefined)
        {
            response.StatusCode = 202;
            return;
        }

        McpResult result = method switch
        {
            "server/discover" => Discovery,
            "initialize" => Initialize[version],
            "ping" => Ping,
            "tools/list" => ToolList,
            "resources/list" => AppsMcpResources.List,
            "resources/read" => AppsMcpResources.Read(args),
            "tools/call" when name is not null && args.Field("arguments").ValueKind is JsonValueKind.Object or JsonValueKind.Undefined
                => await tools.CallAsync(context, name, args.Field("arguments")),
            "tools/call" => new McpInvalid("Invalid params"),
            _ => new McpError(-32601, "Method not found", 200),
        };
        McpJson.Write(response, id, result);
    }

    public static JsonElement Field(this JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    public static string? Text(this JsonElement element, string name) =>
        element.Field(name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
}

internal readonly record struct McpSuccess(object Data);
internal readonly record struct McpFailure(object Data);
internal readonly record struct McpInvalid(string Message);
internal readonly record struct McpError(int Code, string Message, int Status = 400);
internal readonly union McpResult(McpPayload, McpSuccess, McpFailure, McpInvalid, McpError);
