namespace TerraScale.Endpoints;

public interface IUnionResponseWriter<in TUnion>
{
    Task WriteAsync(HttpContext context, TUnion response);
}

public interface IUnionResponseWriterFactory<TUnion>
{
    IUnionResponseWriter<TUnion> Create(
        IServiceProvider services,
        EndpointResponseRegistry registry,
        Action<Type?, int, string?> addProduces);
}

public interface IEndpointResponse<TSelf> : IResult
    where TSelf : IEndpointResponse<TSelf>
{
    static abstract void DescribeResponses(Action<Type?, int, string?> addProduces);
}

public sealed class EndpointResponseRegistry
{
    private readonly Dictionary<Type, Entry> entries = [];
    private readonly Dictionary<Type, Action<Type, Action<Type?, int, string?>>> generics = [];

    public EndpointResponseRegistry Map<TCase>()
        where TCase : IEndpointResponse<TCase>
    {
        entries[typeof(TCase)] = new Entry(new Func<HttpContext, TCase, IResult>(static (_, value) => value), TCase.DescribeResponses);
        return this;
    }

    public EndpointResponseRegistry MapGeneric(Type genericDefinition, Action<Type, Action<Type?, int, string?>> describe)
    {
        ArgumentNullException.ThrowIfNull(genericDefinition);
        ArgumentNullException.ThrowIfNull(describe);
        if (!genericDefinition.IsGenericTypeDefinition || !typeof(IResult).IsAssignableFrom(genericDefinition))
        {
            throw new ArgumentException("Generic response mappings require an open generic IResult type definition.", nameof(genericDefinition));
        }

        generics[genericDefinition] = describe;
        return this;
    }

    public EndpointResponseRegistry RegisterTerraScaleStandardResponses() =>
        Map<ApiNoContent>()
            .Map<ApiRedirect>()
            .Map<ApiBadRequest>()
            .Map<ApiUnauthorized>()
            .Map<ApiForbidden>()
            .Map<ApiNotFound>()
            .Map<ApiConflict>()
            .Map<ApiPayloadTooLarge>()
            .Map<ApiUnsupportedMediaType>()
            .Map<ApiUnprocessableEntity>()
            .Map<ApiRateLimited>()
            .Map<ApiServiceUnavailable>()
            .Map<ApiInternalError>()
            .Map<ApiGatewayTimeout>()
            .MapGeneric(typeof(ApiCreated<>), static (closed, addProduces) =>
                addProduces(closed.GetGenericArguments()[0], StatusCodes.Status201Created, "application/json"));

    public Func<HttpContext, TCase, Task> ResolveResponse<TCase>(IServiceProvider services, Action<Type?, int, string?> addProduces)
        where TCase : IEndpointResponse<TCase>
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(addProduces);
        if (entries.ContainsKey(typeof(TCase)))
        {
            return Resolve<TCase>(services, addProduces);
        }

        TCase.DescribeResponses(addProduces);
        return static (context, value) => value.ExecuteAsync(context);
    }

    public Func<HttpContext, TCase, Task> Resolve<TCase>(IServiceProvider services, Action<Type?, int, string?> addProduces)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(addProduces);

        if (entries.TryGetValue(typeof(TCase), out var entry))
        {
            entry.Describe(addProduces);
            var mapper = (Func<HttpContext, TCase, IResult>)entry.Map;
            return (context, value) => mapper(context, value).ExecuteAsync(context);
        }

        if (typeof(IResult).IsAssignableFrom(typeof(TCase)))
        {
            if (typeof(TCase).IsGenericType && generics.TryGetValue(typeof(TCase).GetGenericTypeDefinition(), out var describe))
            {
                describe(typeof(TCase), addProduces);
            }

            return static (context, value) => value is IResult result
                ? result.ExecuteAsync(context)
                : throw new InvalidOperationException("An endpoint union case returning IResult must not be null.");
        }

        if (typeof(TCase) == typeof(string))
        {
            addProduces(typeof(string), StatusCodes.Status200OK, "text/plain");
            return static (context, value) => value is string text
                ? EndpointJson.WriteTextAsync(context, text)
                : throw new InvalidOperationException("An endpoint union case returning string must not be null.");
        }

        var typeInfo = EndpointJson.GetTypeInfo<TCase>(services);
        addProduces(typeof(TCase), StatusCodes.Status200OK, "application/json");
        return (context, value) => context.Response.WriteAsJsonAsync(value, typeInfo, contentType: null);
    }

    private sealed record Entry(Delegate Map, Action<Action<Type?, int, string?>> Describe);
}

