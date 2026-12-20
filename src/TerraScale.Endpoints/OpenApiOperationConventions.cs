using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace TerraScale.Endpoints;

internal static class OpenApiOperationConventions
{
    internal const string BearerScheme = "BearerAuth";

    private const string ProjectPrefix = "projects/";

    private static readonly string[][] CompoundWords = [["O", "Auth"], ["Open", "Id"]];

    private static readonly HashSet<string> LeadingVerbs = new(StringComparer.Ordinal)
    {
        "Add", "Aggregate", "Change", "Create", "Delete", "Download", "Drop", "Evict", "Get", "Head", "Hydrate", "List",
        "Patch", "Post", "Put", "Query", "Redeliver", "Remove", "Replace", "Restore", "Revoke", "Rotate", "Search", "Set",
        "Test", "Update", "Upsert",
    };

    private static readonly Dictionary<string, string> DisplayWords = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Api"] = "API",
        ["Id"] = "ID",
        ["Jwks"] = "JWKS",
        ["Jwt"] = "JWT",
        ["OAuth"] = "OAuth",
        ["OpenId"] = "OpenID",
        ["Sse"] = "SSE",
        ["Url"] = "URL",
    };

    internal static void Apply(OpenApiOperation operation, OpenApiOperationTransformerContext context)
    {
        var description = context.Description;
        var metadata = description.ActionDescriptor.EndpointMetadata;
        operation.Security = metadata.OfType<IAllowAnonymous>().Any()
            ? []
            : [new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference(BearerScheme, context.Document)] = [] }];
        if (operation.RequestBody is { Required: false, Content: { } content }
            && content.ContainsKey("application/json")
            && metadata.OfType<RequestParametersMetadata>().Any(static parameters => parameters.Properties is not null))
        {
            content.Remove("*/*");
        }

        ApplyIdentity(operation, description, metadata);
        ApplyQueryParameters(operation, metadata);
        ApplyResponseHeaders(operation, metadata);
    }

    private static void ApplyIdentity(OpenApiOperation operation, ApiDescription description, IList<object> metadata)
    {
        var identity = metadata.OfType<EndpointIdentityMetadata>().LastOrDefault();
        var endpointName = metadata.OfType<IEndpointNameMetadata>().LastOrDefault()?.EndpointName;
        var route = OpenApiInclusion.Normalize(description.RelativePath);
        var method = (description.HttpMethod ?? HttpMethods.Get).ToUpperInvariant();
        var words = BaseWords(identity, endpointName, route, method);
        if (identity is { Methods.Count: > 1 } && !string.Equals(words[0], MethodWord(method), StringComparison.Ordinal))
        {
            words.Insert(0, MethodWord(method));
        }

        var twin = identity is null ? null : Twin(identity, route);
        if (twin is not null && IsProjectScoped(route))
        {
            words = ProjectScoped(words);
        }

        if (operation.OperationId is null || string.Equals(operation.OperationId, endpointName, StringComparison.Ordinal))
        {
            operation.OperationId = CamelCase(words);
        }

        if (string.IsNullOrWhiteSpace(operation.Summary))
        {
            operation.Summary = Sentence(words, method);
        }

        if (string.IsNullOrWhiteSpace(operation.Description) && twin is not null)
        {
            operation.Description = IsProjectScoped(route)
                ? $"Project-scoped form of `{method} /{twin}`. It names the project explicitly, so use it with user JWTs."
                : $"Short form of `{method} /{twin}`. The project is inferred from the API key.";
        }
    }

    private static void ApplyQueryParameters(OpenApiOperation operation, IList<object> metadata)
    {
        foreach (var query in metadata.OfType<QueryParameterMetadata>())
        {
            operation.Parameters ??= [];
            if (operation.Parameters.OfType<OpenApiParameter>().FirstOrDefault(parameter =>
                    parameter.In == ParameterLocation.Query && string.Equals(parameter.Name, query.Name, StringComparison.OrdinalIgnoreCase)) is { } existing)
            {
                existing.Description ??= query.Description;
                existing.Required |= query.Required;
                continue;
            }

            operation.Parameters.Add(new OpenApiParameter
            {
                Name = query.Name,
                In = ParameterLocation.Query,
                Description = query.Description,
                Required = query.Required,
                Schema = new OpenApiSchema { Type = query.Type },
            });
        }
    }

    private static void ApplyResponseHeaders(OpenApiOperation operation, IList<object> metadata)
    {
        if (operation.Responses is null)
        {
            return;
        }

        foreach (var header in metadata.OfType<ResponseHeaderMetadata>())
        {
            if (operation.Responses.TryGetValue(header.StatusCode.ToString(CultureInfo.InvariantCulture), out var declared) && declared is OpenApiResponse response)
            {
                (response.Headers ??= new Dictionary<string, IOpenApiHeader>(StringComparer.Ordinal))[header.Name] = new OpenApiHeader
                {
                    Description = header.Description,
                    Required = true,
                    Schema = new OpenApiSchema { Type = header.Type },
                };
            }
        }
    }

    private static List<string> BaseWords(EndpointIdentityMetadata? identity, string? endpointName, string route, string method)
    {
        if ((endpointName ?? identity?.Name) is { Length: > 0 } name && Split(name) is { Count: > 0 } named)
        {
            return named;
        }

        if (identity is not null && Split(TypeStem(identity.EndpointType)) is { Count: > 0 } typed)
        {
            return typed;
        }

        List<string> words = [MethodWord(method)];
        foreach (var segment in route.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment.StartsWith('{'))
            {
                words.Add("By");
            }

            words.AddRange(Split(segment.Split(':', '=', '?')[0]));
        }

        return words;
    }

    private static string TypeStem(Type type)
    {
        var name = type.Name;
        var arity = name.IndexOf('`', StringComparison.Ordinal);
        name = arity < 0 ? name : name[..arity];
        return name.Length > "Endpoint".Length && name.EndsWith("Endpoint", StringComparison.Ordinal) ? name[..^"Endpoint".Length] : name;
    }

    private static string? Twin(EndpointIdentityMetadata identity, string route)
    {
        var routes = identity.Routes.Select(OpenApiInclusion.Normalize).ToArray();
        if (!routes.Any(IsProjectScoped) || routes.All(IsProjectScoped))
        {
            return null;
        }

        if (IsProjectScoped(route))
        {
            var rest = route.IndexOf('/', ProjectPrefix.Length);
            return rest < 0 ? null : route[(rest + 1)..];
        }

        var scope = routes.First(IsProjectScoped);
        var end = scope.IndexOf('/', ProjectPrefix.Length);
        return (end < 0 ? scope : scope[..end]) + "/" + route;
    }

    private static bool IsProjectScoped(string route) =>
        route.StartsWith(ProjectPrefix + "{", StringComparison.OrdinalIgnoreCase);

    private static List<string> ProjectScoped(List<string> words) =>
        words.Count > 1 && LeadingVerbs.Contains(words[0]) && !words.Exists(static word => word.StartsWith("Project", StringComparison.Ordinal))
            ? [words[0], "Project", .. words.Skip(1)]
            : [.. words, "In", "Project"];

    private static List<string> Split(string text)
    {
        List<string> words = [];
        var start = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            var boundary = i == text.Length
                || !char.IsAsciiLetterOrDigit(text[i])
                || (start >= 0 && char.IsAsciiLetterUpper(text[i])
                    && (!char.IsAsciiLetterUpper(text[i - 1]) || (i + 1 < text.Length && char.IsAsciiLetterLower(text[i + 1]))));
            if (boundary && start >= 0)
            {
                words.Add(Capitalize(text[start..i]));
                start = -1;
            }

            if (i < text.Length && char.IsAsciiLetterOrDigit(text[i]) && start < 0)
            {
                start = i;
            }
        }

        foreach (var compound in CompoundWords)
        {
            for (var i = words.Count - compound.Length; i >= 0; i--)
            {
                if (words.Skip(i).Take(compound.Length).SequenceEqual(compound, StringComparer.Ordinal))
                {
                    words.RemoveRange(i, compound.Length);
                    words.Insert(i, string.Concat(compound));
                }
            }
        }

        return words;
    }

    private static string Capitalize(string word) =>
        word.Length == 0 ? word : string.Concat(char.ToUpperInvariant(word[0]).ToString(), word[1..]);

    private static string MethodWord(string method) => Capitalize(method.ToLowerInvariant());

    private static string CamelCase(List<string> words) =>
        string.Concat(words.Select((word, index) => index == 0 ? word.ToLowerInvariant() : word));

    private static string Sentence(List<string> words, string method)
    {
        var shown = words.Count > 1 && string.Equals(words[^1], MethodWord(method), StringComparison.Ordinal) ? words.Take(words.Count - 1) : words;
        return string.Join(' ', shown.Select((word, index) =>
            DisplayWords.TryGetValue(word, out var display) ? display
            : index == 0 ? word
            : word.ToLowerInvariant()));
    }
}
