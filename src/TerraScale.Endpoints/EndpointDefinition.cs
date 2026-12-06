using System.Reflection;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.OpenApi;

namespace TerraScale.Endpoints;

public sealed class EndpointDefinition
{
    private readonly List<string> methods = [];
    private readonly List<string> aliases = [];
    private readonly List<string> tags = [];
    private readonly List<object> metadata = [];
    private readonly List<(Type? Type, int StatusCode, string? ContentType)> responses = [];
    private string[]? acceptedContentTypes;
    private Type? acceptedRequestType;
    private EndpointAuthorization? authorization;
    private bool routeConfigured;

    public string Route { get; private set; } = "/";

    public IReadOnlyList<string> Methods => methods;

    public IReadOnlyList<string> AliasRoutes => aliases;

    public string? Name { get; private set; }

    public string? Summary { get; private set; }

    public string? Description { get; private set; }

    public IReadOnlyList<string> Tags => tags;

    public EndpointDefinition Get(string route) => Method(HttpMethods.Get, route);

    public EndpointDefinition Post(string route) => Method(HttpMethods.Post, route);

    public EndpointDefinition Put(string route) => Method(HttpMethods.Put, route);

    public EndpointDefinition Patch(string route) => Method(HttpMethods.Patch, route);

    public EndpointDefinition Delete(string route) => Method(HttpMethods.Delete, route);

    public EndpointDefinition Verbs(params string[] verbs)
    {
        ArgumentNullException.ThrowIfNull(verbs);
        if (verbs.Length == 0 || verbs.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException("At least one HTTP method is required.", nameof(verbs));
        }

        methods.Clear();
        foreach (var method in verbs)
        {
            var normalized = method.ToUpperInvariant();
            if (!methods.Contains(normalized, StringComparer.Ordinal))
            {
                methods.Add(normalized);
            }
        }

        return this;
    }

    public EndpointDefinition WithRoute(string route)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(route);
        if (!route.StartsWith('/'))
        {
            throw new ArgumentException("The endpoint route must start with '/'.", nameof(route));
        }

        Route = route;
        routeConfigured = true;
        return this;
    }

    public EndpointDefinition Alias(string route)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(route);
        if (!route.StartsWith('/'))
        {
            throw new ArgumentException("An endpoint alias route must start with '/'.", nameof(route));
        }

        if ((routeConfigured && SameRoute(route, Route)) || aliases.Exists(existing => SameRoute(existing, route)))
        {
            throw new ArgumentException($"The endpoint alias route '{route}' duplicates the primary route or another alias.", nameof(route));
        }

        aliases.Add(route);
        return this;
    }

    public EndpointDefinition Aliases(params string[] routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        foreach (var route in routes)
        {
            Alias(route);
        }

        return this;
    }

    public EndpointDefinition Method(string method, string route)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        ArgumentException.ThrowIfNullOrWhiteSpace(route);
        WithRoute(route);
        methods.Clear();
        methods.Add(method.ToUpperInvariant());
        return this;
    }

    public EndpointDefinition WithName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Name = name;
        return this;
    }

    public EndpointDefinition WithSummary(string summary)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(summary);
        Summary = summary;
        return this;
    }

    public EndpointDefinition WithDescription(string description)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        Description = description;
        return this;
    }

    public EndpointDefinition WithTags(params string[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        foreach (var value in values)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value);
            tags.Add(value);
        }

        return this;
    }

    public EndpointDefinition Produces<TResponse>(int statusCode = StatusCodes.Status200OK, string contentType = "application/json") =>
        Produces(typeof(TResponse), statusCode, contentType);

    public EndpointDefinition ProducesSse(int statusCode = StatusCodes.Status200OK) =>
        Produces<string>(statusCode, "text/event-stream");

    public EndpointDefinition Produces(Type responseType, int statusCode = StatusCodes.Status200OK, string contentType = "application/json")
    {
        ArgumentNullException.ThrowIfNull(responseType);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentType);
        if (statusCode is < 100 or > 599)
        {
            throw new ArgumentOutOfRangeException(nameof(statusCode), "The response status code must be between 100 and 599.");
        }

        responses.Add((responseType, statusCode, contentType));
        return this;
    }

    public EndpointDefinition Produces(int statusCode)
    {
        if (statusCode is < 100 or > 599)
        {
            throw new ArgumentOutOfRangeException(nameof(statusCode), "The response status code must be between 100 and 599.");
        }

        responses.Add((null, statusCode, null));
        return this;
    }

    public EndpointDefinition Accepts<TRequest>(params string[] contentTypes) =>
        Accepts(typeof(TRequest), contentTypes);

    public EndpointDefinition Accepts(Type requestType, params string[] contentTypes)
    {
        ArgumentNullException.ThrowIfNull(requestType);
        ArgumentNullException.ThrowIfNull(contentTypes);
        if (contentTypes.Length == 0)
        {
            contentTypes = ["application/json"];
        }
        else if (contentTypes.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException("Content types cannot be empty.", nameof(contentTypes));
        }

        acceptedRequestType = requestType;
        acceptedContentTypes = contentTypes;
        return this;
    }

    public EndpointDefinition AllowAnonymous() => Authorize(new AnonymousAccess());

    public EndpointDefinition RequireAuthorization(params string[] policies)
    {
        ArgumentNullException.ThrowIfNull(policies);
        if (policies.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException("Authorization policy names cannot be empty.", nameof(policies));
        }

        return Authorize(new PolicyAuthorization([.. policies]));
    }

    public EndpointDefinition AuthenticateInHandler() => Authorize(new HandlerAuthentication());

    private EndpointDefinition Authorize(EndpointAuthorization posture)
    {
        if (authorization is not null)
        {
            throw new InvalidOperationException("An endpoint declares exactly one authorization posture.");
        }

        authorization = posture;
        return this;
    }

    public EndpointDefinition ProducesHeader(int statusCode, string name, string description, JsonSchemaType type)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        metadata.Add(new ResponseHeaderMetadata(statusCode, name, description, type));
        return this;
    }

    public EndpointDefinition ExcludeFromOpenApi()
    {
        if (!metadata.OfType<IExcludeFromDescriptionMetadata>().Any(static item => item.ExcludeFromDescription))
        {
            metadata.Add(new ExcludeFromDescriptionAttribute());
        }

        return this;
    }

    public EndpointDefinition QueryParameter(string name, string description, JsonSchemaType type = JsonSchemaType.String, bool required = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        if (metadata.OfType<QueryParameterMetadata>().Any(existing => string.Equals(existing.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException($"The query parameter '{name}' is already documented for this endpoint.", nameof(name));
        }

        metadata.Add(new QueryParameterMetadata(name, description, type, required));
        return this;
    }

    public EndpointDefinition WithMetadata(params object[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        metadata.AddRange(values);
        return this;
    }

    internal void EnsureMappable()
    {
        if (methods.Count == 0 || !routeConfigured)
        {
            throw new InvalidOperationException("An endpoint must select an HTTP method and route.");
        }

        if (authorization is null)
        {
            throw new InvalidOperationException(
                $"Endpoint {string.Join(',', methods)} {Route} must declare AllowAnonymous(), RequireAuthorization(...) or AuthenticateInHandler().");
        }

        if (aliases.Exists(alias => SameRoute(alias, Route)))
        {
            throw new InvalidOperationException($"Endpoint {string.Join(',', methods)} {Route} declares an alias identical to its primary route.");
        }
    }

    private static bool SameRoute(string left, string right) =>
        string.Equals(left.TrimEnd('/'), right.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    internal RouteHandlerBuilder Map(
        IEndpointRouteBuilder routes,
        RequestDelegate handler,
        MethodInfo signature,
        Type? requestType,
        Type responseType,
        IReadOnlyList<JsonPropertyInfo>? requestProperties = null,
        bool validated = false,
        IReadOnlyList<(Type? Type, int StatusCode, string? ContentType)>? unionProduces = null)
    {
        EnsureMappable();

        var pattern = RoutePatternFactory.Parse(Route);
        var primary = routes.MapMethods(Route, methods, handler);
        if (Name is not null)
        {
            primary.WithName(Name);
        }

        var mapped = new List<IEndpointConventionBuilder>(1 + aliases.Count) { primary };
        foreach (var alias in aliases)
        {
            mapped.Add(routes.MapMethods(alias, methods, handler));
        }

        var builder = new RouteHandlerBuilder(mapped);
        builder.WithMetadata(signature);

        if (Summary is not null)
        {
            builder.WithSummary(Summary);
        }

        if (Description is not null)
        {
            builder.WithDescription(Description);
        }

        builder.WithMetadata(new RequestParametersMetadata(requestType, requestProperties, validated));

        if (tags.Count > 0)
        {
            builder.WithTags([.. tags]);
        }
        else if (pattern.PathSegments is [{ Parts: [RoutePatternLiteralPart literal] }, ..])
        {
            builder.WithTags(literal.Content);
        }

        var hasBody = acceptedContentTypes is not null
            || (requestType is not null
                && (!methods.All(RequestBinderMethods.IsBodyless)
                    || (requestProperties is not null && requestProperties.Any(static property => !RequestValues.CanBindFromString(property)))));
        if (hasBody)
        {
            builder.WithMetadata(new AcceptsMetadata(
                acceptedContentTypes ?? ["application/json"],
                acceptedRequestType ?? requestType,
                isOptional: requestProperties is not null));
        }

        if (unionProduces is not null)
        {
            foreach (var produced in unionProduces)
            {
                if (!responses.Exists(existing => existing.StatusCode == produced.StatusCode))
                {
                    builder.WithMetadata(new ProducesResponseTypeMetadata(
                        produced.StatusCode,
                        produced.Type ?? typeof(void),
                        produced.ContentType is null ? null : [produced.ContentType]));
                }
            }
        }
        else if (!typeof(IResult).IsAssignableFrom(responseType)
            && !responses.Exists(static response => response.StatusCode == StatusCodes.Status200OK))
        {
            var contentType = responseType == typeof(string) ? "text/plain" : "application/json";
            builder.WithMetadata(new ProducesResponseTypeMetadata(StatusCodes.Status200OK, responseType, [contentType]));
        }

        foreach (var response in responses)
        {
            builder.WithMetadata(new ProducesResponseTypeMetadata(
                response.StatusCode,
                response.Type ?? typeof(void),
                response.ContentType is null ? null : [response.ContentType]));
        }

        var posture = authorization ?? throw new InvalidOperationException("An endpoint must declare an authorization posture.");
        var authorized = posture switch
        {
            AnonymousAccess => builder.AllowAnonymous(),
            PolicyAuthorization required => builder.RequireAuthorization(required.Policies),
            HandlerAuthentication => builder,
        };

        foreach (var item in metadata)
        {
            authorized.WithMetadata(item);
        }

        return authorized;
    }
}

internal sealed record AnonymousAccess;

internal sealed record PolicyAuthorization(string[] Policies);

internal sealed record HandlerAuthentication;

internal readonly union EndpointAuthorization(AnonymousAccess, PolicyAuthorization, HandlerAuthentication);

internal sealed record ResponseHeaderMetadata(int StatusCode, string Name, string Description, JsonSchemaType Type);

internal sealed record QueryParameterMetadata(string Name, string Description, JsonSchemaType Type, bool Required);

internal sealed record EndpointIdentityMetadata(Type EndpointType, string? Name, IReadOnlyList<string> Routes, IReadOnlyList<string> Methods);

internal sealed record RequestParametersMetadata(Type? RequestType, IReadOnlyList<JsonPropertyInfo>? Properties, bool Validated);

public readonly record struct EmptyRequest;
