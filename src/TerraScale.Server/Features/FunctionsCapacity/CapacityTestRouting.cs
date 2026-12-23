using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Matching;
using TerraScale.Functions.Capacity;
using TerraScale.Functions.Hosting;

namespace TerraScale.Server.Features.FunctionsCapacity;

public sealed class CapacityTestRoute
{
    public static readonly CapacityTestRoute Instance = new();

    private CapacityTestRoute()
    {
    }

    public static bool On(Endpoint endpoint) => endpoint.Metadata.GetMetadata<CapacityTestRoute>() is not null;
}

public sealed class CapacityTestRouting(FunctionsSettings settings, CapacityOptions options) : MatcherPolicy, IEndpointSelectorPolicy
{
    private readonly bool reachable = settings.Enabled && options.TestHooks;

    public override int Order => 0;

    public bool AppliesToEndpoints(IReadOnlyList<Endpoint> endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        return !reachable && endpoints.Any(CapacityTestRoute.On);
    }

    public Task ApplyAsync(HttpContext httpContext, CandidateSet candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        for (var i = 0; i < candidates.Count; i++)
        {
            if (CapacityTestRoute.On(candidates[i].Endpoint))
            {
                candidates.SetValidity(i, false);
            }
        }

        return Task.CompletedTask;
    }
}
