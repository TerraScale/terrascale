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
        "Send `Authorization: Bearer <token>`. API keys (`ts_...`) belong to one project, so the short routes such as "
        + "`/databases/...`, `/buckets/...`, `/webhooks/...`, `/events`, `/analytics`, `/metrics/summary` and `/usage` infer the project from the key. User JWTs act for a user across all of their "
        + "projects and call the project-scoped routes under `/projects/{projectId}/...`.";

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
            BearerFormat = "API key (ts_...) or JWT",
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
        var requestId = new OpenApiHeaderReference(RequestIdentity.Header, document);
        var operationIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var operation in Operations(document))
        {
            foreach (var response in operation.Responses?.Values.OfType<OpenApiResponse>() ?? [])
            {
                (response.Headers ??= new Dictionary<string, IOpenApiHeader>(StringComparer.Ordinal))[RequestIdentity.Header] = requestId;
                foreach (var media in response.Content?.Values.OfType<OpenApiMediaType>() ?? [])
                {
                    media.Schema = WithoutNull(media.Schema);
                }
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
            .ForceDarkMode()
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

        if (options.RenderScalarHeadAsync is { } renderHead)
        {
            var head = await renderHead(context, context.RequestAborted).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(head))
            {
                scalar.AddHeadContent(head);
            }
        }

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
            "git clone https://github.com/TerraScale/terrascale\nversion=0.1.0-local.g$(git -C terrascale rev-parse --short HEAD)\ndotnet pack terrascale/sdk/dotnet/TerraScale.Sdk/TerraScale.Sdk.csproj -c Release -p:PackageVersion=$version -o terrascale-packages\ndotnet add package TerraScale.Sdk --version $version --source ./terrascale-packages"),
        SdkEntry(
            "TypeScript",
            "Install the official TypeScript, React, and Next.js SDK with live queries and signals. [Read the TypeScript SDK docs](/docs/sdk-typescript).",
            "git clone https://github.com/TerraScale/terrascale\n(cd terrascale/sdk/ts && bun install --frozen-lockfile && bun pm pack)\nbun add ./terrascale/sdk/ts/terrascale-sdk-0.1.0.tgz"),
        SdkEntry(
            "Go",
            "Install the zero-dependency Go SDK with `iter.Seq2` streaming and live query cache. [Read the Go SDK docs](/docs/sdk-go).",
            "go get github.com/TerraScale/terrascale/sdk/go@main"),
        SdkEntry(
            "Rust",
            "Install the async Rust SDK with Tokio watch streams and causal bookmarks. [Read the Rust SDK docs](/docs/sdk-rust).",
            "cargo add terrascale-sdk --git https://github.com/TerraScale/terrascale"),
    ];

    private static JsonObject SdkEntry(string lang, string description, string source) => new()
    {
        ["lang"] = lang,
        ["description"] = description,
        ["source"] = source,
    };

    internal static IEnumerable<OpenApiOperation> Operations(OpenApiDocument document) =>
        document.Paths?.Values.SelectMany(static path => path.Operations?.Values ?? Enumerable.Empty<OpenApiOperation>()) ?? [];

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
