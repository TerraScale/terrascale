using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.OpenApi;
using TerraScale.Endpoints.Binding;

namespace TerraScale.Endpoints;

[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.NonPublicMethods | DynamicallyAccessedMemberTypes.PublicConstructors)]
public abstract class EndpointBase : IEndpoint
{
    private EndpointDefinition? definition;
    private HttpContext? httpContext;

    private protected static readonly IAsyncEnumerable<System.ComponentModel.DataAnnotations.ValidationResult> NoValidation =
        AsyncEnumerable.Empty<System.ComponentModel.DataAnnotations.ValidationResult>();

    private protected EndpointBase()
    {
    }

    public abstract void Configure();

    protected HttpContext HttpContext =>
        httpContext ?? throw new InvalidOperationException("HttpContext is only available while handling a request.");

    protected EndpointDefinition Definition =>
        definition ?? throw new InvalidOperationException("Endpoint configuration is only available from Configure().");

    protected EndpointDefinition Get(string route) => Definition.Get(route);
    protected EndpointDefinition Post(string route) => Definition.Post(route);
    protected EndpointDefinition Put(string route) => Definition.Put(route);
    protected EndpointDefinition Patch(string route) => Definition.Patch(route);
    protected EndpointDefinition Delete(string route) => Definition.Delete(route);
    protected EndpointDefinition Verbs(params string[] methods) => Definition.Verbs(methods);
    protected EndpointDefinition Route(string route) => Definition.WithRoute(route);
    protected EndpointDefinition Alias(string route) => Definition.Alias(route);
    protected EndpointDefinition Aliases(params string[] routes) => Definition.Aliases(routes);
    protected EndpointDefinition Name(string name) => Definition.WithName(name);
    protected EndpointDefinition Summary(string summary) => Definition.WithSummary(summary);
    protected EndpointDefinition Description(string description) => Definition.WithDescription(description);
    protected EndpointDefinition Tags(params string[] tags) => Definition.WithTags(tags);
    protected EndpointDefinition Produces<T>(int statusCode = StatusCodes.Status200OK, string contentType = "application/json") =>
        Definition.Produces<T>(statusCode, contentType);
    protected EndpointDefinition Produces(int statusCode) => Definition.Produces(statusCode);
    protected EndpointDefinition ProducesHeader(int statusCode, string name, string description, JsonSchemaType type) =>
        Definition.ProducesHeader(statusCode, name, description, type);
    protected EndpointDefinition ProducesSse(int statusCode = StatusCodes.Status200OK) => Definition.ProducesSse(statusCode);
    protected EndpointDefinition Accepts<T>(params string[] contentTypes) => Definition.Accepts<T>(contentTypes);
    protected EndpointDefinition AllowAnonymous() => Definition.AllowAnonymous();
    protected EndpointDefinition RequireAuthorization(params string[] policies) => Definition.RequireAuthorization(policies);
    protected EndpointDefinition AuthenticateInHandler() => Definition.AuthenticateInHandler();
    protected EndpointDefinition Metadata(params object[] metadata) => Definition.WithMetadata(metadata);
    protected EndpointDefinition ExcludeFromOpenApi() => Definition.ExcludeFromOpenApi();
    protected EndpointDefinition QueryParameter(string name, string description, JsonSchemaType type = JsonSchemaType.String, bool required = false) =>
        Definition.QueryParameter(name, description, type, required);

    public RouteHandlerBuilder Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        var configured = new EndpointDefinition();
        definition = configured;
        try
        {
            Configure();
        }
        finally
        {
            definition = null;
        }

        configured.EnsureMappable();
        var endpointType = GetType();
        if (routes.ServiceProvider.GetService<IServiceProviderIsService>() is { } isService && !isService.IsService(endpointType))
        {
            throw new InvalidOperationException(
                $"Endpoint '{endpointType.FullName}' is not registered. Register it with AddTerraScaleEndpoints() before mapping.");
        }

        var descriptors = routes.ServiceProvider.GetService<EndpointCatalog>()?.Services;
        var builder = MapCore(routes, configured, new EndpointActivator(endpointType, routes.ServiceProvider, descriptors));
        builder.WithMetadata(new EndpointIdentityMetadata(endpointType, configured.Name, [configured.Route, .. configured.AliasRoutes], [.. configured.Methods]));
        return builder;
    }

    private protected abstract RouteHandlerBuilder MapCore(IEndpointRouteBuilder routes, EndpointDefinition definition, EndpointActivator activator);

    private protected static Task Reject(HttpContext context, Validation invalid) =>
        ApiErrors.WriteAsync(context, StatusCodes.Status400BadRequest, ApiErrors.ValidationCode, invalid.Message);

    private protected static Task Reject(HttpContext context, UnsupportedMediaType unsupported) =>
        ApiErrors.WriteAsync(context, StatusCodes.Status415UnsupportedMediaType, ApiErrors.UnsupportedMediaTypeCode, unsupported.Message);

    private protected bool UsesDefaultBinding(Type bindingBase) =>
        GetType().GetMethod("BindAsync", BindingFlags.Instance | BindingFlags.NonPublic, [typeof(CancellationToken)])?.DeclaringType == bindingBase;

    private protected bool UsesDefaultValidation(Type validationBase, Type requestType) =>
        GetType().GetMethod("ValidateAsync", BindingFlags.Instance | BindingFlags.NonPublic, [requestType, typeof(CancellationToken)])?.DeclaringType == validationBase;

    internal void Attach(HttpContext context) => httpContext = context;
}

internal sealed class EndpointActivator
{
    private readonly Lazy<Func<EndpointBase>>? directFactory;
    private readonly ObjectFactory? factory;
    private readonly Type endpointType;
    private readonly bool disposable;
    private readonly bool asyncDisposable;

    internal EndpointActivator(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] Type endpointType,
        IServiceProvider rootServices,
        IServiceCollection? descriptors)
    {
        this.endpointType = endpointType;
        asyncDisposable = typeof(IAsyncDisposable).IsAssignableFrom(endpointType);
        disposable = !asyncDisposable && typeof(IDisposable).IsAssignableFrom(endpointType);
        directFactory = TryBuildDirectFactory(endpointType, rootServices, descriptors, disposable || asyncDisposable);
        factory = directFactory is null && endpointType.GetConstructors() is [_]
            ? ActivatorUtilities.CreateFactory(endpointType, Type.EmptyTypes)
            : null;
    }

    internal TEndpoint Activate<TEndpoint>(HttpContext context)
        where TEndpoint : EndpointBase
    {
        TEndpoint endpoint;
        if (directFactory is not null)
        {
            endpoint = (TEndpoint)directFactory.Value();
        }
        else
        {
            endpoint = (TEndpoint)(factory is null ? context.RequestServices.GetRequiredService(endpointType) : Create(context));
        }

        endpoint.Attach(context);
        return endpoint;
    }

    private static Lazy<Func<EndpointBase>>? TryBuildDirectFactory(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] Type endpointType,
        IServiceProvider rootServices,
        IServiceCollection? descriptors,
        bool isDisposable)
    {
        if (isDisposable || endpointType.GetConstructors() is not [var ctor])
        {
            return null;
        }

        var parameters = ctor.GetParameters();
        if (parameters.Length == 0)
        {
            return CompiledOnFirstUse(Expression.New(ctor));
        }

        if (descriptors is null)
        {
            return null;
        }

        var arguments = new Expression[parameters.Length];
        for (var i = 0; i < parameters.Length; i++)
        {
            var param = parameters[i];
            var paramType = param.ParameterType;
            if (param.IsDefined(typeof(FromKeyedServicesAttribute), inherit: false)
                || paramType == typeof(IServiceProvider)
                || paramType == typeof(IServiceScope)
                || (paramType.IsGenericType && paramType.GetGenericTypeDefinition() == typeof(IEnumerable<>)))
            {
                return null;
            }

            if (TryGetSingletonLifetime(descriptors, paramType, out var isSingleton))
            {
                if (!isSingleton)
                {
                    return null;
                }

                var resolved = rootServices.GetService(paramType);
                if (resolved is null)
                {
                    if (!param.HasDefaultValue)
                    {
                        return null;
                    }

                    resolved = param.DefaultValue;
                }

                arguments[i] = Expression.Constant(resolved, paramType);
            }
            else if (param.HasDefaultValue)
            {
                arguments[i] = Expression.Constant(param.DefaultValue, paramType);
            }
            else
            {
                return null;
            }
        }

        return CompiledOnFirstUse(Expression.New(ctor, arguments));
    }

    private static Lazy<Func<EndpointBase>> CompiledOnFirstUse(NewExpression creation) =>
        new(() => Expression.Lambda<Func<EndpointBase>>(creation).Compile());

    private static bool TryGetSingletonLifetime(IServiceCollection descriptors, Type paramType, out bool isSingleton)
    {
        var genericDef = paramType.IsGenericType ? paramType.GetGenericTypeDefinition() : null;
        for (var i = descriptors.Count - 1; i >= 0; i--)
        {
            var descriptor = descriptors[i];
            if (descriptor.IsKeyedService)
            {
                continue;
            }

            if (descriptor.ServiceType == paramType || (genericDef is not null && descriptor.ServiceType == genericDef))
            {
                isSingleton = descriptor.Lifetime == ServiceLifetime.Singleton;
                return true;
            }
        }

        isSingleton = false;
        return false;
    }

    private object Create(HttpContext context)
    {
        var instance = factory!(context.RequestServices, null);
        if (asyncDisposable)
        {
            context.Response.RegisterForDisposeAsync((IAsyncDisposable)instance);
        }
        else if (disposable)
        {
            context.Response.RegisterForDispose((IDisposable)instance);
        }

        return instance;
    }
}
