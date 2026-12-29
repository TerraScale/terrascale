using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Matching;
using TerraScale.Endpoints;

namespace TerraScale.Server.Features.Channels;

public sealed class ChannelsRoute
{
    public static readonly ChannelsRoute Instance = new();

    private ChannelsRoute()
    {
    }

    public static bool On(Endpoint endpoint) => endpoint.Metadata.GetMetadata<ChannelsRoute>() is not null;
}

public sealed class ChannelsOffRouting : MatcherPolicy, IEndpointSelectorPolicy
{
    public override int Order => 0;

    public bool AppliesToEndpoints(IReadOnlyList<Endpoint> endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        return endpoints.Any(ChannelsRoute.On);
    }

    public Task ApplyAsync(HttpContext httpContext, CandidateSet candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        for (var i = 0; i < candidates.Count; i++)
        {
            if (ChannelsRoute.On(candidates[i].Endpoint))
            {
                candidates.SetValidity(i, false);
            }
        }

        return Task.CompletedTask;
    }

    public static void Register(IServiceCollection services)
    {
        services.AddSingleton<MatcherPolicy, ChannelsOffRouting>();
        services.AddTerraScaleEndpoints(Array.Empty<EndpointRegistration>(), static options =>
        {
            var previous = options.ShouldIncludeInOpenApi;
            options.ShouldIncludeInOpenApi = description =>
                !description.ActionDescriptor.EndpointMetadata.OfType<ChannelsRoute>().Any() && (previous?.Invoke(description) ?? true);
        });
    }
}
