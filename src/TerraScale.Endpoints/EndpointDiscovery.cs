using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace TerraScale.Endpoints;

public sealed class EndpointCatalog
{
    private readonly IServiceCollection? services;
    private readonly Dictionary<Type, EndpointRegistration> registrations = [];
    private Type[] endpointTypes = [];
    private Task pendingDisposal = Task.CompletedTask;

    internal EndpointCatalog(IServiceCollection? services = null)
    {
        this.services = services;
    }

    internal IServiceCollection? Services => services;

    public IReadOnlyList<Type> Types => endpointTypes;

    public int Count => endpointTypes.Length;

    public Task MappingScopeDisposal => pendingDisposal;

    internal void Add(IServiceCollection services, IEnumerable<EndpointRegistration> endpoints)
    {
        foreach (var endpoint in endpoints)
        {
            ArgumentNullException.ThrowIfNull(endpoint, nameof(endpoints));
            if (registrations.TryAdd(endpoint.EndpointType, endpoint))
            {
                endpoint.AddTo(services);
            }
        }

        endpointTypes = [.. registrations.Keys.OrderBy(type => type.FullName, StringComparer.Ordinal)];
    }

    public void Map(IEndpointRouteBuilder routes, IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(routes);
        ArgumentNullException.ThrowIfNull(services);

        var scope = services.CreateAsyncScope();
        try
        {
            foreach (var endpointType in endpointTypes)
            {
                var provider = typeof(EndpointBase).IsAssignableFrom(endpointType) ? scope.ServiceProvider : services;
                var endpoint = (IEndpoint)provider.GetRequiredService(endpointType);
                endpoint.Map(routes);
            }
        }
        finally
        {
            var disposal = scope.DisposeAsync();
            pendingDisposal = disposal.IsCompletedSuccessfully ? Task.CompletedTask : disposal.AsTask();
        }
    }
}
