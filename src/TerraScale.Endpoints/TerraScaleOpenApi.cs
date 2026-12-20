using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace TerraScale.Endpoints;

internal static class TerraScaleOpenApi
{
    private const string ApiSummary =
        "Multi-region document database with typed collections, real foreign keys, live queries, files, webhooks, auth, and billing.";

    private const string BearerDescription =
        "Send `Authorization: Bearer <token>` with a project API key or session token.";

    private const string ScalarHeadPatch = """
        <style>
        :root,body.light-mode,body.dark-mode,.light-mode,.dark-mode,.scalar-app{--scalar-color-orange:var(--ts-cat-teal)!important;--scalar-color-yellow:var(--ts-cat-teal)!important;--scalar-color-purple:var(--ts-cat-cobalt)!important;--scalar-custom-header-height:56px}
        .scalar-app{--scalar-font:var(--ts-font-sans);--scalar-font-code:var(--ts-font-mono);--scalar-semibold:500;--scalar-bold:600;--scalar-micro:0.8125rem;--scalar-mini:0.8125rem;--scalar-small:0.8125rem;--scalar-font-size-5:0.8125rem;--scalar-font-size-6:0.8125rem}
        .scalar-app h1,.scalar-app h2,.scalar-app h3,.scalar-app strong{font-weight:500}
        .scalar-app .sidebar-pages,.scalar-app aside [class*="custom-scroll"]{padding-bottom:64px!important}
        .scalar-app .sidebar-footer,.scalar-app [class*="powered-by"]{position:relative;z-index:2;padding:10px 16px!important;background:var(--ts-bg)!important;border-top:1px solid var(--ts-line)!important}
        .scalar-app .sidebar-heading-type,.scalar-app [class*="http-badge"],.scalar-app .badge,.scalar-app kbd{font-size:0.8125rem!important;line-height:1.2!important}
        .scalar-app pre,.scalar-app .scalar-code-block,.scalar-app .scalar-codeblock-pre{overflow-x:auto;scrollbar-width:thin}
        .scalar-app .scalar-card pre,.scalar-app .scalar-card pre code,.scalar-app .cm-content,.scalar-app .cm-line{white-space:pre-wrap!important;overflow-wrap:anywhere!important;word-break:break-word!important}
        .scalar-app img[src*="logo-terrascale-principal.svg"]{display:block;height:28px;width:auto;margin-bottom:12px}
        html[data-theme="light"] .scalar-app img[src*="logo-terrascale-principal.svg"]{filter:brightness(0)}
        .ts-api-header .ts-api-github{display:none}
        </style>
        <script>
        (function(){
        if(!document.documentElement.lang)document.documentElement.lang='en';
        function sync(){
        if(!document.body)return;
        var light=document.documentElement.dataset.theme==='light';
        var want=light?'light-mode':'dark-mode';
        var drop=light?'dark-mode':'light-mode';
        if(document.body.classList.contains(drop))document.body.classList.remove(drop);
        if(!document.body.classList.contains(want))document.body.classList.add(want);
        }
        function attach(){
        sync();
        if(document.body)new MutationObserver(sync).observe(document.body,{attributes:true,attributeFilter:['class']});
        new MutationObserver(sync).observe(document.documentElement,{attributes:true,attributeFilter:['data-theme']});
        }
        if(document.readyState==='loading')document.addEventListener('DOMContentLoaded',attach);
        else attach();
        })();
        </script>
        """;

    private const string RequestIdDescription =
        "Customer request correlation ULID; retained across authenticated first-party hops. Request logs are tenant-scoped and best effort.";

    private static readonly KeyValuePair<ScalarTarget, ScalarClient>[] FeaturedClients =
    [
        new(ScalarTarget.Shell, ScalarClient.Curl),
        new(ScalarTarget.CSharp, ScalarClient.HttpClient),
        new(ScalarTarget.JavaScript, ScalarClient.Fetch),
        new(ScalarTarget.Go, ScalarClient.Native),
        new(ScalarTarget.Rust, ScalarClient.Reqwest),
    ];

    internal static void Finish(OpenApiDocument document, EndpointOptions options)
    {
        var siteOrigin = NormalizeOrigin(options.PublicUrl);
        document.Info ??= new OpenApiInfo();
        document.Info.Title = options.Title;
        document.Info.Summary = ApiSummary;
        document.Info.Version = options.ApiVersion;
        document.Info.Description = options.Description;
        document.Info.TermsOfService = ResolveSiteUri(siteOrigin, "/terms");
        document.Info.Contact = new OpenApiContact
        {
            Name = "Support",
            Email = "support@terrascale.tech",
        };
        document.Info.Extensions ??= new Dictionary<string, IOpenApiExtension>(StringComparer.Ordinal);
        document.Info.Extensions["x-scalar-links"] = new JsonNodeExtension(BuildScalarLinks());
        document.Info.Extensions["x-scalar-sdk-installation"] = new JsonNodeExtension(BuildSdkInstallations());
        document.ExternalDocs = new OpenApiExternalDocs
        {
            Description = "Docs",
            Url = ResolveSiteUri(siteOrigin, "/docs"),
        };
        document.Servers =
        [
            new OpenApiServer
            {
                Url = options.ServerUrl ?? "/",
                Description = options.ServerUrl is null ? "The TerraScale node serving this document" : options.Title,
            },
        ];

        document.Components ??= new OpenApiComponents();
        document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>(StringComparer.Ordinal);
        document.Components.SecuritySchemes[OpenApiOperationConventions.BearerScheme] = new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.Http,
            Scheme = "bearer",
            BearerFormat = "API key (ts_key_...) or session token (ts_sess_...)",
            Description = BearerDescription,
        };
        document.Components.Headers ??= new Dictionary<string, IOpenApiHeader>(StringComparer.Ordinal);
        document.Components.Headers[RequestIdentity.Header] = new OpenApiHeader
        {
            Description = RequestIdDescription,
            Schema = new OpenApiSchema { Type = JsonSchemaType.String, MinLength = 26, MaxLength = 26 },
        };
        document.Components.Headers["X-TerraScale-Bookmark"] = new OpenApiHeader
        {
            Description = "Causal replication bookmark (origin:seq:hlc) returned by mutating endpoints and accepted on subsequent requests for read-your-writes consistency.",
            Schema = new OpenApiSchema { Type = JsonSchemaType.String },
        };
        document.Components.Headers["X-TerraScale-Bookmark-Status"] = new OpenApiHeader
        {
            Description = "Result of causal bookmark synchronization on this node (reached, timeout, throttled, or error).",
            Schema = new OpenApiSchema { Type = JsonSchemaType.String },
        };
        document.Components.Headers["X-TerraScale-Regions"] = new OpenApiHeader
        {
            Description = "Comma-separated list of active regions serving the target database.",
            Schema = new OpenApiSchema { Type = JsonSchemaType.String },
        };
        document.Components.Headers["X-TerraScale-Read-Token"] = new OpenApiHeader
        {
            Description = "Short-lived signed read token (v0.<payload>.<signature>) issued for edge-cached read endpoints.",
            Schema = new OpenApiSchema { Type = JsonSchemaType.String },
        };

        OpenApiShapes.Apply(document);
        NormalizeDeleteMe(document);
        var requestId = new OpenApiHeaderReference(RequestIdentity.Header, document);
        var operationIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var operation in Operations(document))
        {
            if (operation.Description is { Length: > 0 } description && description.Contains("use it with user JWTs.", StringComparison.Ordinal))
            {
                operation.Description = description.Replace("use it with user JWTs.", "use it with user session tokens or project API keys.", StringComparison.Ordinal);
            }

            foreach (var response in operation.Responses?.Values.OfType<OpenApiResponse>() ?? [])
            {
                (response.Headers ??= new Dictionary<string, IOpenApiHeader>(StringComparer.Ordinal))[RequestIdentity.Header] = requestId;
                foreach (var media in response.Content?.Values.OfType<OpenApiMediaType>() ?? [])
                {
                    media.Schema = WithoutNull(media.Schema);
                }
            }

            if (operation.Parameters?.Any(static p => string.Equals(p.Name, "afterSeq", StringComparison.OrdinalIgnoreCase)) == true
                && operation.Responses?.Values.Any(static r => r.Content?.ContainsKey("text/event-stream") == true) == true)
            {
                operation.Parameters.Add(new OpenApiParameter
                {
                    Name = "Last-Event-ID",
                    In = ParameterLocation.Header,
                    Description = "Resume after a previously received event ID (nodeId:restoreEpoch:seq:hlc). Takes precedence over afterSeq.",
                    Schema = new OpenApiSchema { Type = JsonSchemaType.String },
                });
            }

            if (operation.OperationId is { Length: > 0 } id)
            {
                var unique = id;
                for (var suffix = 2; !operationIds.Add(unique); suffix++)
                {
                    unique = id + suffix.ToString(CultureInfo.InvariantCulture);
                }

                operation.OperationId = unique;
            }
        }

        OpenApiErrorResponses.Apply(document);
        OrderTags(document, options);
    }

    internal static Task WriteDocumentAsync(HttpContext context)
    {
        var options = context.RequestServices.GetRequiredService<EndpointOptions>();
        if (context.Request.RouteValues.TryGetValue("documentName", out var raw)
            && raw is string name
            && !string.Equals(name, options.Version, StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }

        return WriteAliasAsync(context);
    }

    internal static async Task WriteAliasAsync(HttpContext context)
    {
        var cache = context.RequestServices.GetRequiredService<OpenApiDocumentCache>();
        var payload = await cache.GetBytesAsync(context.RequestServices, context.RequestAborted).ConfigureAwait(false);
        context.Response.Headers.CacheControl = "public, max-age=300";
        context.Response.Headers.Vary = "Accept-Encoding";
        context.Response.ContentType = "application/json;charset=utf-8";
        context.Response.ContentLength = payload.Length;
        await context.Response.Body.WriteAsync(payload, context.RequestAborted).ConfigureAwait(false);
    }

    internal static async Task ConfigureScalarAsync(ScalarOptions scalar, EndpointOptions options, HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-cache";
        scalar
            .WithTitle(options.Title.EndsWith(" API", StringComparison.OrdinalIgnoreCase) ? $"{options.Title} Reference" : $"{options.Title} API Reference")
            .WithTheme(ScalarTheme.DeepSpace)
            .HideDarkModeToggle()
            .WithJsonDocumentDownload()
            .WithDefaultHttpClient(ScalarTarget.Shell, ScalarClient.Curl)
            .WithFeaturedClients(FeaturedClients)
            .WithDynamicBaseServerUrl()
            .EnablePersistentAuthentication()
            .AddPreferredSecuritySchemes(OpenApiOperationConventions.BearerScheme)
            .DisableDefaultFonts()
            .DisableTelemetry()
            .DisableAgent()
            .DisableMcp()
            .HideClientButton()
            .HideDeveloperTools()
            .WithOpenApiRoutePattern(options.OpenApiRoute)
            .AddDocument(options.Version, options.Title, options.OpenApiRoute, isDefault: true);
        if (options.FaviconUrl is { Length: > 0 } favicon)
        {
            scalar.WithFavicon(favicon);
        }

        var head = options.RenderScalarHeadAsync is { } renderHead
            ? await renderHead(context, context.RequestAborted).ConfigureAwait(false)
            : string.Empty;
        scalar.AddHeadContent(string.IsNullOrWhiteSpace(head) ? ScalarHeadPatch : head + "\n" + ScalarHeadPatch);

        if (options.RenderScalarHeaderAsync is { } renderHeader)
        {
            var header = await renderHeader(context, context.RequestAborted).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(header))
            {
                scalar.AddHeaderContent(header);
            }
        }
    }

    private static Uri NormalizeOrigin(string? raw) =>
        Uri.TryCreate(raw?.Trim(), UriKind.Absolute, out var uri)
            ? new Uri(uri.GetLeftPart(UriPartial.Authority), UriKind.Absolute)
            : new Uri("https://terrascale.tech", UriKind.Absolute);

    private static Uri ResolveSiteUri(Uri origin, string path) => new(origin, path);

    private static JsonArray BuildScalarLinks() =>
    [
        ScalarLink("Status", "https://status.terrascale.tech"),
    ];

    private static JsonObject ScalarLink(string name, string url) => new()
    {
        ["name"] = name,
        ["url"] = url,
    };

    private static JsonArray BuildSdkInstallations() =>
    [
        SdkEntry(
            "C#",
            "Install the official .NET SDK with typed collections, relations, live queries, and exhaustive union outcomes. [Read the .NET SDK docs](/docs/sdk-dotnet).",
            "TAG=\"sdks-v0.1.0\"\nREPO=\"https://github.com/TerraScale/terrascale\"\nPKG=\"TerraScale.Sdk.0.1.0.nupkg\"\nmkdir -p ./packages\ncurl -fsSL \"$REPO/releases/download/$TAG/$PKG\" \\\n  -o \"./packages/$PKG\"\ndotnet add package TerraScale.Sdk \\\n  --version 0.1.0 --source ./packages"),
        SdkEntry(
            "TypeScript",
            "Install the official TypeScript, React, and Next.js SDK with live queries and signals. [Read the TypeScript SDK docs](/docs/sdk-typescript).",
            "TAG=\"sdks-v0.1.0\"\nREPO=\"https://github.com/TerraScale/terrascale\"\nPKG=\"terrascale-sdk-0.1.0.tgz\"\nbun add \"$REPO/releases/download/$TAG/$PKG\""),
        SdkEntry(
            "Go",
            "Install the zero-dependency Go SDK with `iter.Seq2` streaming and live query cache. [Read the Go SDK docs](/docs/sdk-go).",
            "go get github.com/TerraScale/terrascale/sdk/go@v0.1.0"),
        SdkEntry(
            "Rust",
            "Install the async Rust SDK with Tokio watch streams and causal bookmarks. [Read the Rust SDK docs](/docs/sdk-rust).",
            "cargo add terrascale-sdk \\\n  --git https://github.com/TerraScale/terrascale \\\n  --tag sdks-v0.1.0"),
    ];

    private static JsonObject SdkEntry(string lang, string description, string source) => new()
    {
        ["lang"] = lang,
        ["description"] = description,
        ["source"] = source,
    };

    internal static IEnumerable<OpenApiOperation> Operations(OpenApiDocument document) =>
        document.Paths?.Values.SelectMany(static path => path.Operations?.Values ?? Enumerable.Empty<OpenApiOperation>()) ?? [];

    private static void NormalizeDeleteMe(OpenApiDocument document)
    {
        if (document.Paths is null || !document.Paths.TryGetValue("/auth/me", out var path) || path.Operations is null)
        {
            return;
        }

        OpenApiOperation? operation = null;
        foreach (var entry in path.Operations)
        {
            if (string.Equals(entry.Key.ToString(), "DELETE", StringComparison.OrdinalIgnoreCase))
            {
                operation = entry.Value;
                break;
            }
        }

        if (operation is null)
        {
            return;
        }

        if (operation.Parameters is { Count: > 0 } parameters)
        {
            for (var i = parameters.Count - 1; i >= 0; i--)
            {
                if (parameters[i] is { In: ParameterLocation.Query, Name: "password" or "code" })
                {
                    parameters.RemoveAt(i);
                }
            }
        }

        if (operation.RequestBody is null)
        {
            var schema = document.Components?.Schemas?.ContainsKey("AccountStepUpRequest") == true
                ? (IOpenApiSchema)new OpenApiSchemaReference("AccountStepUpRequest", document)
                : new OpenApiSchema
                {
                    Type = JsonSchemaType.Object,
                    Properties = new Dictionary<string, IOpenApiSchema>(StringComparer.Ordinal)
                    {
                        ["password"] = new OpenApiSchema { Type = JsonSchemaType.String, Description = "Current account password when step-up verification requires it." },
                        ["code"] = new OpenApiSchema { Type = JsonSchemaType.String, Description = "Current TOTP or single-use recovery code when two-factor authentication is enabled." },
                    },
                };
            operation.RequestBody = new OpenApiRequestBody
            {
                Required = false,
                Description = "Optional step-up verification credentials (`password` and/or `code`). Never pass credentials in URL query parameters.",
                Content = new Dictionary<string, IOpenApiMediaType>(StringComparer.Ordinal)
                {
                    ["application/json"] = new OpenApiMediaType { Schema = schema },
                },
            };
        }
    }

    private static IOpenApiSchema? WithoutNull(IOpenApiSchema? schema)
    {
        if (schema is OpenApiSchema { Type: null, OneOf: { Count: 2 } oneOf } && oneOf.Count(IsNullOnly) == 1)
        {
            return oneOf.First(static candidate => !IsNullOnly(candidate));
        }

        if (schema is OpenApiSchema { Type: { } type } concrete && (type & JsonSchemaType.Null) != 0 && type != JsonSchemaType.Null)
        {
            var copy = (OpenApiSchema)concrete.CreateShallowCopy();
            copy.Type = type & ~JsonSchemaType.Null;
            return copy;
        }

        return schema;
    }

    private static bool IsNullOnly(IOpenApiSchema schema) => schema is OpenApiSchema { Type: JsonSchemaType.Null };

    private static void OrderTags(OpenApiDocument document, EndpointOptions options)
    {
        if (document.Tags is not { Count: > 0 } existing)
        {
            return;
        }

        var remaining = existing.Where(static tag => tag.Name is not null).ToDictionary(static tag => tag.Name!, StringComparer.OrdinalIgnoreCase);
        var ordered = new List<OpenApiTag>(remaining.Count);
        foreach (var curated in options.Tags)
        {
            if (curated.Name is { } name && remaining.Remove(name, out var tag))
            {
                tag.Description ??= curated.Description;
                tag.ExternalDocs ??= curated.ExternalDocs;
                ordered.Add(tag);
            }
        }

        ordered.AddRange(remaining.Values.OrderBy(static tag => tag.Name, StringComparer.Ordinal));
        document.Tags = new HashSet<OpenApiTag>(ordered);
    }
}

internal sealed class OpenApiDocumentCache(EndpointOptions options)
{
    private readonly Lock gate = new();
    private Task<byte[]>? cached;

    public async ValueTask<byte[]> GetBytesAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var provider = services.GetRequiredKeyedService<IOpenApiDocumentProvider>(options.Version.ToLowerInvariant());
        Task<byte[]> pending;
        lock (gate)
        {
            pending = cached ??= Task.Run(() => BuildAsync(provider), CancellationToken.None);
        }

        try
        {
            return await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch when (!cancellationToken.IsCancellationRequested)
        {
            lock (gate)
            {
                if (ReferenceEquals(cached, pending))
                {
                    cached = null;
                }
            }

            throw;
        }
    }

    private static async Task<byte[]> BuildAsync(IOpenApiDocumentProvider provider)
    {
        var document = await provider.GetOpenApiDocumentAsync(CancellationToken.None).ConfigureAwait(false);
        using var text = new StringWriter(CultureInfo.InvariantCulture);
        document.SerializeAs(OpenApiSpecVersion.OpenApi3_1, new OpenApiJsonWriter(text));
        return Encoding.UTF8.GetBytes(text.ToString());
    }
}
