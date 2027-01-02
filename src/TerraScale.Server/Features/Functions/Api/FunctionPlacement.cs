using System.Globalization;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Functions.Api;

public sealed record RunHere;

public sealed record AnsweredElsewhere;

public readonly union PlacementOutcome(RunHere, AnsweredElsewhere, FunctionProblem);

public sealed class FunctionPlacement(
    FunctionsAccess access,
    FunctionService functions,
    FunctionDeployments deployments,
    DatabaseCatchUp catchUp,
    PeerDiscovery discovery,
    RegionProxyClient proxy,
    ReplicationLatencyTracker latency,
    ServerConfig server)
{
    public const string AsOfHeader = "X-TerraScale-Functions-As-Of";

    public async ValueTask<PlacementOutcome> PlaceAsync(HttpContext context, string projectId, string function, string environment, byte[] body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var hopped = DatabaseRegionProxyMiddleware.HasHopHeader(context.Request);
        var asOf = await AsOfAsync(projectId, function, environment, cancellationToken);
        if (hopped
            && long.TryParse(context.Request.Headers[AsOfHeader].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var sent)
            && asOf < sent)
        {
            _ = await access.CatchUpWithSenderAsync(context, cancellationToken);
        }

        var needed = await DatabasesAsync(projectId, function, environment, cancellationToken);
        if (needed is not IReadOnlyList<DatabaseInfo> databases)
        {
            return FunctionProblem.Of(needed);
        }

        if (databases.All(database => DatabaseRegions.AllowsRegion(database.Regions, server.Region)))
        {
            return new RunHere();
        }

        var placed = databases.Where(static database => database.Regions.Count > 0).ToList();
        var shared = placed.Skip(1).Aggregate(placed[0].Regions, static (regions, database) => [.. regions.Intersect(database.Regions, StringComparer.OrdinalIgnoreCase)]);
        var names = string.Join(", ", placed.Select(static database => $"{database.Name} ({string.Join(", ", database.Regions)})"));
        if (shared.Count == 0)
        {
            return FunctionProblem.Conflict(
                "function_databases_apart",
                $"The function {function} was not run, because no region holds all the databases it may use: {names}. Give these databases a region in common, or remove the grant for one of them.");
        }

        return hopped
            ? new FunctionProblem(StatusCodes.Status503ServiceUnavailable, "region_routing_loop", $"The databases {names} could not be routed from {server.Region}. The function was not run.", TimeSpan.FromSeconds(2))
            : await ForwardAsync(context, body, shared, names, asOf, cancellationToken);
    }

    private async ValueTask<PlacementOutcome> ForwardAsync(HttpContext context, byte[] body, IReadOnlyList<string> regions, string names, long asOf, CancellationToken cancellationToken)
    {
        DatabaseRegionProxyMiddleware.ClearLocalBillingState(context);
        context.Request.Headers[AsOfHeader] = asOf.ToString(CultureInfo.InvariantCulture);
        foreach (var peer in DatabaseRegionProxyMiddleware.SelectTargetPeers(discovery, regions, latency))
        {
            context.Request.Body = new MemoryStream(body, writable: false);
            switch (await proxy.ForwardAsync(context, peer, regions, CancellationToken.None, cancellationToken))
            {
                case RegionProxied:
                    return new AnsweredElsewhere();
                case RegionProxyTransportFailed { Connected: false } or RegionProxyDeferred:
                    break;
                case RegionProxyTransportFailed or RegionProxyTimedOut:
                    return new FunctionProblem(
                        StatusCodes.Status502BadGateway,
                        FunctionIdempotency.OutcomeUnknown,
                        "The server that ran the function was lost before it answered, so the function may have had an effect. It was not run again; check its effects before you retry.");
            }
        }

        return new FunctionProblem(
            StatusCodes.Status503ServiceUnavailable,
            "region_unavailable",
            $"No server could be reached in a region that holds the databases of this function: {names}. The function was not run; retry shortly.",
            TimeSpan.FromSeconds(5));
    }

    private async ValueTask<long> AsOfAsync(string projectId, string function, string environment, CancellationToken cancellationToken)
    {
        var changed = await functions.FindAsync(projectId, function, false, cancellationToken) is FunctionRecord record ? record.UpdatedAt.UtcTicks : 0;
        return changed > 0 && await deployments.DeploymentAsync(projectId, function, environment, cancellationToken) is DeploymentRecord { ActivatedAt: not null } deployment
            ? Math.Max(changed, deployment.UpdatedAt.UtcTicks)
            : changed;
    }

    private async ValueTask<FunctionResult<IReadOnlyList<DatabaseInfo>>> DatabasesAsync(string projectId, string function, string environment, CancellationToken cancellationToken)
    {
        var found = await deployments.EnvironmentAsync(projectId, environment, cancellationToken);
        if (found is not EnvironmentRecord mappings)
        {
            return Unless404(FunctionProblem.Of(found));
        }

        var looked = await functions.FindAsync(projectId, function, false, cancellationToken);
        if (looked is not FunctionRecord record)
        {
            return Unless404(FunctionProblem.Of(looked));
        }

        var names = record.Grants
            .Where(static grant => grant.Kind is "database" or "queue")
            .Select(static grant => grant.Name.Split('/')[0])
            .Select(logical => mappings.Databases.TryGetValue(logical, out var mapped) ? mapped : logical)
            .Where(name => !PlatformIdentity.IsHiddenDatabase(projectId, name))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);
        var databases = new List<DatabaseInfo>();
        foreach (var name in names)
        {
            switch (await catchUp.FindDatabaseAsync(projectId, name, cancellationToken))
            {
                case DatabaseInfo database:
                    databases.Add(database);
                    break;
                case SystemNotFound:
                    break;
                case SystemStorageError or PeersUndecided:
                    return new FunctionProblem(StatusCodes.Status503ServiceUnavailable, "functions_unavailable", $"The database {name} could not be looked up right now. The function was not run.", TimeSpan.FromSeconds(1));
            }
        }

        return databases;
    }

    private static FunctionResult<IReadOnlyList<DatabaseInfo>> Unless404(FunctionProblem problem) =>
        problem.Status == StatusCodes.Status404NotFound ? new List<DatabaseInfo>() : problem;
}
