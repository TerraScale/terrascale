using System.Text.Json;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Mcp;

internal static class McpDefinitions
{
    private static readonly object Text = new { type = "string" };
    private static readonly object Project = new { type = "string", description = "Project ID, defaults to the project header or API key." };
    private static readonly object Database = new { type = "string", description = "Database name, defaults to the database header." };

    public static readonly object[] All =
    [
        Define("me", "Show identity, key scopes or projects, and current request context.", new { }),
        Define("login", "Use info or browser for PKCE instructions. Otherwise send email and password, email_code with email then code, or challenge_token and code for MFA. Keep returned credentials private.",
            new { method = new { type = "string", @enum = new[] { "password", "email_code", "info", "browser" } }, email = Text, password = Text, challenge_token = Text, code = Text }, write: true),
        Define("sign_out", "Revoke the current bearer session. API keys are managed separately.", new { }, write: true),
        Define("use_context", "Check access and return exact headers to resend on future requests.", new { project_id = Project, database = Database }),
        Define("inspect", "Explore projects, databases, collections or the schema for one collection.", new { project_id = Project, database = Database, collection = Text }),
        Define("guide", "Read a workflow guide. Omit topic or use list for the topic index.", new { topic = Text }),
        Define("search_tools", "Find API operations by intent, category and access. Use their names with describe_tool and execute.",
            new { query = Text, category = Text, access = new { type = "string", @enum = new[] { "read", "write", "admin" } }, limit = new { type = "integer", minimum = 1, maximum = 25, @default = 10 } }),
        Define("describe_tool", "Look up one name or up to five names for scopes, route, schemas and execute examples.",
            new { name = Text, names = new { type = "array", items = Text, minItems = 1, maxItems = 5 } }),
        Define("execute", "Run one catalog operation with flat arguments or {path, query, body}. Check access and confirm destructive actions first. Pass a bookmark for causal reads. Binary results come back base64 with encoding base64.",
            new
            {
                name = Text,
                arguments = new { type = "object" },
                project_id = Project,
                database = Database,
                bookmark = Text,
                bypass_cache = new { type = "boolean" },
                headers = new { type = "object", description = "Optional If-Match, If-None-Match, Idempotency-Key or Last-Event-ID.", additionalProperties = Text },
                body_encoding = new { type = "string", @enum = new[] { "utf8", "base64" }, description = "Use base64 to upload binary object bodies." },
            }, write: true, required: ["name"]),
    ];

    private static readonly Dictionary<string, JsonElement> Properties = All
        .Select(tool => JsonSerializer.SerializeToElement(tool, ServerJson.Options))
        .ToDictionary(tool => tool.Text("name")!, tool => tool.Field("inputSchema").Field("properties"), StringComparer.Ordinal);

    public static bool Valid(string name, JsonElement args)
    {
        if (!Properties.TryGetValue(name, out var properties))
        {
            return false;
        }
        if (args.ValueKind == JsonValueKind.Undefined)
        {
            return true;
        }
        foreach (var arg in args.EnumerateObject())
        {
            var kind = arg.Value.ValueKind;
            var valid = properties.Field(arg.Name).Text("type") switch
            {
                "string" => kind == JsonValueKind.String,
                "integer" => kind == JsonValueKind.Number,
                "boolean" => kind is JsonValueKind.True or JsonValueKind.False,
                "array" => kind == JsonValueKind.Array,
                "object" => kind == JsonValueKind.Object,
                _ => false,
            };
            if (!valid)
            {
                return false;
            }
        }
        return true;
    }

    private static object Define(string name, string description, object properties, bool write = false, params string[] required) =>
        new
        {
            name,
            description,
            inputSchema = new { type = "object", properties, required, additionalProperties = false },
            annotations = new { readOnlyHint = !write, destructiveHint = name is "execute" or "sign_out", idempotentHint = !write || name == "sign_out", openWorldHint = name is "execute" or "login" },
        };
}
