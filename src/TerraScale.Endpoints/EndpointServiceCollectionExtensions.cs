using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.OpenApi;
using TerraScale.Endpoints.Razor;

namespace TerraScale.Endpoints;

internal static class RequestBinderMethods
{
    internal static bool IsBodyless(string method) =>
        HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsDelete(method) || HttpMethods.IsOptions(method);
}

public static class EndpointServiceCollectionExtensions
{
    extension(IServiceCollection services)
    {
        public IServiceCollection AddTerraScaleEndpoints(IEnumerable<EndpointRegistration> endpoints, Action<EndpointOptions>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(endpoints);

            if (FindSingleton<EndpointCatalog>(services) is { } catalog && FindSingleton<EndpointOptions>(services) is { } options)
            {
                var documentName = options.Version;
                configure?.Invoke(options);
                Validate(options);
                if (!string.Equals(documentName, options.Version, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("The OpenAPI document version cannot change after the first AddTerraScaleEndpoints call.");
                }
            }
            else
            {
                options = new EndpointOptions();
                options.RegisterTerraScaleStandardResponses();
                configure?.Invoke(options);
                Validate(options);
                catalog = new EndpointCatalog(services);
                services.AddSingleton(options);
                services.AddSingleton<OpenApiDocumentCache>();
                services.AddSingleton(catalog);
                services.PostConfigure<Microsoft.AspNetCore.Http.Json.JsonOptions>(static json => EndpointJson.EnsureResolvers(json.SerializerOptions));
                AddRazor(services);
                AddOpenApi(services, options);
            }

            catalog.Add(services, endpoints);
            return services;
        }

        [RequiresUnreferencedCode(EndpointDiscovery.ReflectionMessage)]
        public IServiceCollection AddTerraScaleEndpoints(IEnumerable<Type> endpointTypes, Action<EndpointOptions>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(endpointTypes);
            return services.AddTerraScaleEndpoints(endpointTypes.Select(EndpointRegistration.FromType).ToArray(), configure);
        }

        [RequiresUnreferencedCode(EndpointDiscovery.ReflectionMessage)]
        public IServiceCollection AddTerraScaleEndpoints(IEnumerable<Assembly> assemblies, Action<EndpointOptions>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(assemblies);
            return services.AddTerraScaleEndpoints(assemblies.Distinct().SelectMany(EndpointDiscovery.Discover), configure);
        }

        [RequiresUnreferencedCode(EndpointDiscovery.ReflectionMessage)]
        public IServiceCollection AddTerraScaleEndpoints(Assembly assembly, Action<EndpointOptions>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(assembly);
            return services.AddTerraScaleEndpoints([assembly], configure);
        }
    }

    extension(IEndpointRouteBuilder routes)
    {
        public IEndpointRouteBuilder MapTerraScaleEndpoints()
        {
            ArgumentNullException.ThrowIfNull(routes);
            var catalog = routes.ServiceProvider.GetService<EndpointCatalog>()
                ?? throw new InvalidOperationException("Call AddTerraScaleEndpoints() before MapTerraScaleEndpoints().");
            catalog.Map(routes, routes.ServiceProvider);
            return routes;
        }

        public IEndpointConventionBuilder MapTerraScaleOpenApi()
        {
            ArgumentNullException.ThrowIfNull(routes);
            var options = routes.ServiceProvider.GetRequiredService<EndpointOptions>();
            var docs = routes.MapGroup(string.Empty);
            if (!options.DocsEnabled)
            {
                return docs;
            }

            docs.MapGet(options.OpenApiRoute, TerraScaleOpenApi.WriteDocumentAsync).ExcludeFromDescription();
            if (options.OpenApiAliasRoute is { } alias)
            {
                docs.MapGet(alias, TerraScaleOpenApi.WriteAliasAsync).ExcludeFromDescription();
            }

            docs.MapScalarApiReference(options.ScalarRoute, (scalar, context) => TerraScaleOpenApi.ConfigureScalarAsync(scalar, options, context))
                .ExcludeFromDescription();
            return docs;
        }
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "TerraScale hosts run Razor component SSR on the JIT runtime; trimmed hosts must not render Razor results.")]
    private static void AddRazor(IServiceCollection services)
    {
        services.TryAddScoped<RazorFragmentRenderer>();
        services.AddRazorComponents();
    }

    private static T? FindSingleton<T>(IServiceCollection services)
        where T : class
    {
        for (var i = services.Count - 1; i >= 0; i--)
        {
            if (services[i] is { ServiceType: var type, IsKeyedService: false, ImplementationInstance: T instance } && type == typeof(T))
            {
                return instance;
            }
        }

        return null;
    }

    private static void Validate(EndpointOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Title);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Version);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ApiVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.OpenApiRoute);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ScalarRoute);
        if (options.OpenApiAliasRoute is { } alias && !alias.StartsWith('/'))
        {
            throw new ArgumentException("The OpenAPI alias route must start with '/'.", nameof(options));
        }

        if (options.ServerUrl is { } server && !server.StartsWith('/') && !Uri.TryCreate(server, UriKind.Absolute, out _))
        {
            throw new ArgumentException("The OpenAPI server URL must be absolute or start with '/'.", nameof(options));
        }
    }

    private static void AddOpenApi(IServiceCollection services, EndpointOptions options) =>
        services.AddOpenApi(options.Version, openApi =>
        {
            openApi.OpenApiVersion = OpenApiSpecVersion.OpenApi3_1;
            var defaultInclude = openApi.ShouldInclude;
            openApi.ShouldInclude = description => defaultInclude(description) && OpenApiInclusion.Allows(description, options);
            openApi
                .AddSchemaTransformer((schema, context, _) =>
                {
                    OpenApiSchemaConventions.Apply(schema, context);
                    return Task.CompletedTask;
                })
                .AddOperationTransformer(AddRequestParametersAsync)
                .AddOperationTransformer((operation, context, _) =>
                {
                    OpenApiOperationConventions.Apply(operation, context);
                    return Task.CompletedTask;
                })
                .AddDocumentTransformer((document, _, _) =>
                {
                    TerraScaleOpenApi.Finish(document, options);
                    return Task.CompletedTask;
                });
        });

    private static async Task AddRequestParametersAsync(
        OpenApiOperation operation,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken)
    {
        var description = context.Description;
        if (description.ActionDescriptor.EndpointMetadata.OfType<RequestParametersMetadata>().FirstOrDefault() is not { } metadata)
        {
            return;
        }

        var requestSchema = metadata is { RequestType: { } requestType, Properties: not null }
            ? await context.GetOrCreateSchemaAsync(requestType, null, cancellationToken).ConfigureAwait(false)
            : null;
        var properties = metadata.Properties ?? [];
        var route = RoutePatternFactory.Parse("/" + description.RelativePath);
        var routeBound = new HashSet<JsonPropertyInfo>();
        var routeOptional = new HashSet<JsonPropertyInfo>();
        foreach (var routeParameter in route.Parameters)
        {
            var property = Find(properties, routeParameter.Name) is { } match && RequestValues.CanBindFromString(match) && !RequestValues.IsQueryOnly(match)
                ? match
                : null;
            if (property is not null)
            {
                (routeParameter.IsOptional || routeParameter.Default is not null ? routeOptional : routeBound).Add(property);
            }

            await AddAsync(routeParameter.Name, ParameterLocation.Path, property, required: true).ConfigureAwait(false);
        }

        if (metadata.Properties is null)
        {
            return;
        }

        var bodyless = description.HttpMethod is { } method && RequestBinderMethods.IsBodyless(method);
        var remaining = properties.Where(property => !routeBound.Contains(property)).ToList();
        var bodyKept = !bodyless || remaining.Exists(property => !RequestValues.CanBindFromString(property));
        var queryBindable = remaining.Where(property => RequestValues.CanBindFromString(property) && (bodyless || RequestValues.IsQueryOnly(property))).ToList();
        foreach (var property in queryBindable)
        {
            var queryOnlyProperty = RequestValues.IsQueryOnly(property);
            var mustSend = (IsRequired(property, metadata) || (queryOnlyProperty && IsRequiredParameter(property))) && !routeOptional.Contains(property);
            await AddAsync(property.Name, ParameterLocation.Query, property, mustSend && (!bodyKept || queryOnlyProperty)).ConfigureAwait(false);
        }

        if (!bodyKept)
        {
            operation.RequestBody = null;
            return;
        }

        if (operation.RequestBody is OpenApiRequestBody body
            && remaining.Exists(property => !RequestValues.CanBindFromString(property) && IsRequired(property, metadata)))
        {
            body.Required = true;
        }

        var supplied = routeBound.Concat(queryBindable).Select(property => property.Name).ToHashSet(StringComparer.Ordinal);
        var queryOnly = remaining.Where(RequestValues.IsQueryOnly).Select(property => property.Name).ToHashSet(StringComparer.Ordinal);
        if (requestSchema is OpenApiSchema schema
            && (schema.Required?.Overlaps(supplied) == true || schema.Properties?.Keys.Any(queryOnly.Contains) == true)
            && operation.RequestBody is OpenApiRequestBody { Content: { } content })
        {
            var relaxed = (OpenApiSchema)schema.CreateShallowCopy();
            if (schema.Required is { } required)
            {
                relaxed.Required = new HashSet<string>(required.Where(name => !supplied.Contains(name)), StringComparer.Ordinal);
            }

            if (schema.Properties is { } members)
            {
                relaxed.Properties = members.Where(member => !queryOnly.Contains(member.Key)).ToDictionary(StringComparer.Ordinal);
            }

            foreach (var media in content.Values.OfType<OpenApiMediaType>())
            {
                media.Schema = relaxed;
            }
        }

        async Task AddAsync(string name, ParameterLocation location, JsonPropertyInfo? property, bool required)
        {
            operation.Parameters ??= [];
            if (operation.Parameters.Any(parameter => parameter.In == location && string.Equals(parameter.Name, name, StringComparison.Ordinal)))
            {
                return;
            }

            var schema = property is not null && requestSchema?.Properties?.TryGetValue(property.Name, out var propertySchema) == true
                ? propertySchema
                : await context.GetOrCreateSchemaAsync(property?.PropertyType ?? typeof(string), null, cancellationToken).ConfigureAwait(false);
            operation.Parameters.Add(new OpenApiParameter { Name = name, In = location, Required = required, Schema = schema });
        }
    }

    private static bool IsRequired(JsonPropertyInfo property, RequestParametersMetadata metadata) =>
        property.IsRequired || (metadata.Validated && HasRequiredAttribute(property));

    private static bool IsRequiredParameter(JsonPropertyInfo property) =>
        property.Options.RespectRequiredConstructorParameters && property.AssociatedParameter is { HasDefaultValue: false };

    private static bool HasRequiredAttribute(JsonPropertyInfo property) =>
        property.AttributeProvider?.IsDefined(typeof(RequiredAttribute), inherit: true) == true
        || property.AssociatedParameter?.AttributeProvider?.IsDefined(typeof(RequiredAttribute), inherit: true) == true;

    private static JsonPropertyInfo? Find(IReadOnlyList<JsonPropertyInfo> properties, string name) =>
        properties.FirstOrDefault(property => property.Name == name)
        ?? (properties.Count(property => string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) == 1
            ? properties.First(property => string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            : null);
}
