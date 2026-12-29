using System.Globalization;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using Microsoft.OpenApi;

namespace TerraScale.Endpoints;

internal static class OpenApiErrorResponses
{
    private const string JsonContentType = "application/json";

    private static readonly HashSet<string> EnvelopeProperties = new(StringComparer.Ordinal) { "code", "message", "requestId", "errors" };

    private static readonly Dictionary<int, SharedResponse> Shared = new()
    {
        [StatusCodes.Status400BadRequest] = new("BadRequest", "The request is malformed or failed validation. `errors` maps fields to validation messages when present.", false),
        [StatusCodes.Status401Unauthorized] = new("Unauthorized", "Authentication failed: the credentials or bearer token are missing, expired or invalid.", false),
        [StatusCodes.Status402PaymentRequired] = new("PaymentRequired", "The plan or usage quota does not allow this request (`plan_limit_exceeded`).", false),
        [StatusCodes.Status403Forbidden] = new("Forbidden", "The caller is authenticated but lacks the scope or access this request needs.", false),
        [StatusCodes.Status404NotFound] = new("NotFound", "The resource does not exist or is not visible to the caller.", false),
        [StatusCodes.Status409Conflict] = new("Conflict", "The request conflicts with the current state, such as a duplicate name or a unique constraint.", false),
        [StatusCodes.Status412PreconditionFailed] = new("PreconditionFailed", "A conditional request header such as `If-Match` did not match the current resource.", false),
        [StatusCodes.Status413PayloadTooLarge] = new("PayloadTooLarge", "The request body exceeds the allowed size.", false),
        [StatusCodes.Status415UnsupportedMediaType] = new("UnsupportedMediaType", "The request `Content-Type` is not supported.", false),
        [StatusCodes.Status422UnprocessableEntity] = new("UnprocessableEntity", "The request is well-formed but cannot be processed in its current form or exceeds an execution budget.", false),
        [StatusCodes.Status429TooManyRequests] = new("TooManyRequests", "Too many requests. Wait for the `Retry-After` interval before retrying.", true),
        [StatusCodes.Status500InternalServerError] = new("InternalError", "An unexpected server error occurred. Include `requestId` when you report it.", false),
        [StatusCodes.Status502BadGateway] = new("BadGateway", "An upstream service failed to complete the request.", false),
        [StatusCodes.Status503ServiceUnavailable] = new("ServiceUnavailable", "The service or one of its dependencies is temporarily unavailable. A quota check can fail with `quota_unavailable`. `server_memory_low` means that the server is short of memory and does not open another database right now; nothing was read or written. Honor `Retry-After` when present.", true),
    };

    internal static void Apply(OpenApiDocument document)
    {
        var components = document.Components ??= new OpenApiComponents();
        if (EnvelopeId(components) is not { } envelope)
        {
            return;
        }

        var retired = new HashSet<string>(StringComparer.Ordinal);
        foreach (var operation in TerraScaleOpenApi.Operations(document))
        {
            if (operation.Tags?.Any(static tag => tag.Name is "Databases" or "Collections" or "Documents" or "Transactions" or "Realtime") == true)
            {
                AddMissing(document, components, operation, envelope, StatusCodes.Status402PaymentRequired);
                AddMissing(document, components, operation, envelope, StatusCodes.Status503ServiceUnavailable);
            }

            if (operation.Security is { Count: > 0 })
            {
                AddMissing(document, components, operation, envelope, StatusCodes.Status401Unauthorized);
            }

            foreach (var (code, response) in operation.Responses?.ToArray() ?? [])
            {
                if (int.TryParse(code, NumberStyles.None, CultureInfo.InvariantCulture, out var status)
                    && Shared.TryGetValue(status, out var shared)
                    && response is OpenApiResponse inline
                    && StandardEnvelope(inline, status, components) is { } replaced)
                {
                    Register(document, components, shared, envelope);
                    operation.Responses![code] = new OpenApiResponseReference(shared.Name, document);
                    retired.Add(replaced);
                }
            }
        }

        retired.Remove(envelope);
        Prune(document, components, retired);
    }

    private static void AddMissing(OpenApiDocument document, OpenApiComponents components, OpenApiOperation operation, string envelope, int status)
    {
        var code = status.ToString(CultureInfo.InvariantCulture);
        if (operation.Responses?.ContainsKey(code) == true)
        {
            return;
        }

        var shared = Shared[status];
        Register(document, components, shared, envelope);
        (operation.Responses ??= [])[code] = new OpenApiResponseReference(shared.Name, document);
    }

    private static void Prune(OpenApiDocument document, OpenApiComponents components, HashSet<string> retired)
    {
        if (retired.Count == 0)
        {
            return;
        }

        var references = new SchemaReferences();
        new OpenApiWalker(references).Walk(document);
        foreach (var id in retired.Where(id => !references.Ids.Contains(id)))
        {
            components.Schemas?.Remove(id);
        }
    }

    private static void Register(OpenApiDocument document, OpenApiComponents components, SharedResponse shared, string envelope)
    {
        var responses = components.Responses ??= new Dictionary<string, IOpenApiResponse>(StringComparer.Ordinal);
        if (responses.ContainsKey(shared.Name))
        {
            return;
        }

        var headers = new Dictionary<string, IOpenApiHeader>(StringComparer.Ordinal)
        {
            [RequestIdentity.Header] = new OpenApiHeaderReference(RequestIdentity.Header, document),
        };
        if (shared.RetryAfter)
        {
            var componentHeaders = components.Headers ??= new Dictionary<string, IOpenApiHeader>(StringComparer.Ordinal);
            componentHeaders.TryAdd(HeaderNames.RetryAfter, new OpenApiHeader
            {
                Description = "Seconds to wait before retrying the request.",
                Schema = new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int64", Minimum = "0" },
            });
            headers[HeaderNames.RetryAfter] = new OpenApiHeaderReference(HeaderNames.RetryAfter, document);
        }

        responses[shared.Name] = new OpenApiResponse
        {
            Description = shared.Description,
            Headers = headers,
            Content = new Dictionary<string, IOpenApiMediaType>(StringComparer.Ordinal)
            {
                [JsonContentType] = new OpenApiMediaType { Schema = new OpenApiSchemaReference(envelope, document) },
            },
        };
    }

    private static string? StandardEnvelope(OpenApiResponse response, int status, OpenApiComponents components) =>
        (string.IsNullOrEmpty(response.Description) || string.Equals(response.Description, ReasonPhrases.GetReasonPhrase(status), StringComparison.Ordinal))
        && response.Headers?.Keys.All(static name => string.Equals(name, RequestIdentity.Header, StringComparison.OrdinalIgnoreCase)) != false
        && response.Links is not { Count: > 0 }
        && response.Extensions is not { Count: > 0 }
        && response.Content is { Count: 1 } content
        && content.TryGetValue(JsonContentType, out var media)
        && media is OpenApiMediaType { Example: null, Examples: not { Count: > 0 }, Encoding: not { Count: > 0 }, Schema: OpenApiSchemaReference { Reference.Id: { } id } }
        && components.Schemas?.TryGetValue(id, out var schema) == true
        && IsEnvelope(schema)
            ? id
            : null;

    private static string? EnvelopeId(OpenApiComponents components)
    {
        if (components.Schemas is not { Count: > 0 } schemas)
        {
            return null;
        }

        return schemas.TryGetValue(nameof(ApiErrorBody), out var preferred) && IsEnvelope(preferred)
            ? nameof(ApiErrorBody)
            : schemas.Where(static entry => IsEnvelope(entry.Value)).Select(static entry => entry.Key).FirstOrDefault();
    }

    private static bool IsEnvelope(IOpenApiSchema schema) =>
        schema is { Properties: { } properties, Required: { } required }
        && properties.ContainsKey("code")
        && properties.ContainsKey("message")
        && properties.ContainsKey("requestId")
        && properties.Keys.All(EnvelopeProperties.Contains)
        && required.Contains("code")
        && required.Contains("message");

    private readonly record struct SharedResponse(string Name, string Description, bool RetryAfter);

    private sealed class SchemaReferences : OpenApiVisitorBase
    {
        internal HashSet<string> Ids { get; } = new(StringComparer.Ordinal);

        public override void Visit(IOpenApiReferenceHolder referenceHolder)
        {
            if (referenceHolder is OpenApiSchemaReference { Reference.Id: { } id })
            {
                Ids.Add(id);
            }
        }
    }
}
