using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace TerraScale.Endpoints;

internal static class TerraScaleOpenApi
{
    private const string BearerDescription =
        "Send `Authorization: Bearer <token>`. API keys (`ts_...`) belong to one project, so the short routes such as "
        + "`/databases/...`, `/buckets/...`, `/webhooks/...`, `/events`, `/analytics`, `/metrics/summary` and `/usage` infer the project from the key. User JWTs act for a user across all of their "
        + "projects and call the project-scoped routes under `/projects/{projectId}/...`.";

    private const string RequestIdDescription =
        "Customer request correlation ULID; retained across authenticated first-party hops. Request logs are tenant-scoped and best effort.";

    internal static void Finish(OpenApiDocument document, EndpointOptions options)
    {
        document.Info ??= new OpenApiInfo();
        document.Info.Title = options.Title;
        document.Info.Version = options.ApiVersion;
        document.Info.Description = options.Description;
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

    internal static void ConfigureScalar(ScalarOptions scalar, EndpointOptions options)
    {
        scalar
            .WithTitle(options.Title.EndsWith(" API", StringComparison.OrdinalIgnoreCase) ? $"{options.Title} Reference" : $"{options.Title} API Reference")
            .WithTheme(ScalarTheme.DeepSpace)
            .ForceDarkMode()
            .WithDefaultHttpClient(ScalarTarget.Shell, ScalarClient.Curl)
            .WithDynamicBaseServerUrl()
            .EnablePersistentAuthentication()
            .AddPreferredSecuritySchemes(OpenApiOperationConventions.BearerScheme)
            .DisableDefaultFonts()
            .DisableTelemetry()
            .DisableAgent()
            .WithOpenApiRoutePattern(options.OpenApiRoute)
            .AddDocument(options.Version, options.Title, options.OpenApiRoute, isDefault: true);
        if (options.FaviconUrl is { Length: > 0 } favicon)
        {
            scalar.WithFavicon(favicon);
        }
    }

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
