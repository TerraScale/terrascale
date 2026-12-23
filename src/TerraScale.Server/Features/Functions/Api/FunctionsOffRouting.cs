using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Matching;
using TerraScale.Endpoints;

namespace TerraScale.Server.Features.Functions.Api;

public sealed class FunctionsRoute
{
    public static readonly FunctionsRoute Instance = new();

    private FunctionsRoute()
    {
    }

    public static bool On(Endpoint endpoint) => endpoint.Metadata.GetMetadata<FunctionsRoute>() is not null;
}

public sealed class FunctionsOffRouting : MatcherPolicy, IEndpointSelectorPolicy
{
    public override int Order => 0;

    public bool AppliesToEndpoints(IReadOnlyList<Endpoint> endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        return endpoints.Any(FunctionsRoute.On);
    }

    public Task ApplyAsync(HttpContext httpContext, CandidateSet candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        for (var i = 0; i < candidates.Count; i++)
        {
            if (FunctionsRoute.On(candidates[i].Endpoint))
            {
                candidates.SetValidity(i, false);
            }
        }

        return Task.CompletedTask;
    }

    public static void Register(IServiceCollection services)
    {
        services.AddSingleton<MatcherPolicy, FunctionsOffRouting>();
        services.AddTerraScaleEndpoints(Array.Empty<EndpointRegistration>(), static options =>
        {
            var previous = options.ShouldIncludeInOpenApi;
            options.ShouldIncludeInOpenApi = description =>
                !description.ActionDescriptor.EndpointMetadata.OfType<FunctionsRoute>().Any() && (previous?.Invoke(description) ?? true);
        });
    }
}
