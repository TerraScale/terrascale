using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Matching;
using TerraScale.Endpoints;
using TerraScale.Functions.Hosting;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Functions.Api;

public sealed class FunctionsRoute
{
    public static readonly FunctionsRoute Instance = new();

    private FunctionsRoute()
    {
    }

    public static bool On(Endpoint endpoint) => endpoint.Metadata.GetMetadata<FunctionsRoute>() is not null;
}

public sealed class FunctionsRouting(FunctionsSettings settings) : MatcherPolicy, IEndpointSelectorPolicy
{
    public override int Order => 0;

    public bool AppliesToEndpoints(IReadOnlyList<Endpoint> endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        return endpoints.Any(FunctionsRoute.On);
    }

    public Task ApplyAsync(HttpContext httpContext, CandidateSet candidates)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(candidates);
        if (settings.Enabled)
        {
            return ApplyForCallerAsync(httpContext, candidates);
        }

        Hide(candidates);
        return Task.CompletedTask;
    }

    private static async Task ApplyForCallerAsync(HttpContext context, CandidateSet candidates)
    {
        for (var i = 0; i < candidates.Count; i++)
        {
            if (!candidates.IsValidCandidate(i) || !FunctionsRoute.On(candidates[i].Endpoint))
            {
                continue;
            }

            if (!await ShownAsync(context, candidates[i].Values?["projectId"] as string))
            {
                Hide(candidates);
            }

            return;
        }
    }

    private static async ValueTask<bool> ShownAsync(HttpContext context, string? projectId)
    {
        var services = context.RequestServices;
        if ((!HttpHardeningMiddleware.IsPublicForwarded(context.Request) && context.Request.Path.StartsWithSegments("/internal", StringComparison.OrdinalIgnoreCase))
            || (!HttpHardeningMiddleware.IsPublicForwarded(context.Request) && DatabaseRegionProxyMiddleware.HasHopHeader(context.Request) && services.GetRequiredService<PeerAuth>().Verify(context) is PeerAuthorized))
        {
            return true;
        }

        var products = services.GetRequiredService<PlatformProductAccess>();
        var auth = services.GetRequiredService<RequestAuth>();
        var cancellationToken = context.RequestAborted;
        if (projectId is { Length: > 0 } && !await OnAsync(products, projectId, cancellationToken))
        {
            return false;
        }

        return await auth.ResolveCallerAsync(context, cancellationToken) switch
        {
            AuthenticatedApiKey key when projectId is { Length: > 0 } => key.ProjectId == projectId,
            AuthenticatedApiKey key => await OnAsync(products, key.ProjectId, cancellationToken),
            AuthenticatedUser user when projectId is { Length: > 0 } => await auth.CanUserReadProjectAsync(projectId, user.UserId, cancellationToken),
            AuthenticatedUser user => await products.CheckAsync(user.UserId, PlatformFeatures.Functions, cancellationToken) is PlatformFeatureEnabled,
            UnauthorizedCaller => projectId is { Length: > 0 },
        };
    }

    private static async ValueTask<bool> OnAsync(PlatformProductAccess products, string projectId, CancellationToken cancellationToken) =>
        await products.CheckFunctionsAsync(projectId, cancellationToken) switch
        {
            PlatformFeatureEnabled or SystemStorageError => true,
            PlatformFeatureDisabled => false,
        };

    private static void Hide(CandidateSet candidates)
    {
        for (var i = 0; i < candidates.Count; i++)
        {
            if (FunctionsRoute.On(candidates[i].Endpoint))
            {
                candidates.SetValidity(i, false);
            }
        }
    }

    public static void Register(IServiceCollection services)
    {
        services.AddSingleton<MatcherPolicy, FunctionsRouting>();
        services.AddTerraScaleEndpoints(Array.Empty<EndpointRegistration>(), static options =>
        {
            var previous = options.ShouldIncludeInOpenApi;
            options.ShouldIncludeInOpenApi = description =>
                !description.ActionDescriptor.EndpointMetadata.OfType<FunctionsRoute>().Any() && (previous?.Invoke(description) ?? true);
        });
    }
}
