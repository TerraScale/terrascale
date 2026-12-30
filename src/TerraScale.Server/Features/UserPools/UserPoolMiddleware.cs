using System.Globalization;
using System.Text.Json;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Consistency;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.UserPools;

public sealed record UserPoolRoute(bool Creates = false, bool OnOwner = true, bool Grows = false, bool Reads = false);

public sealed class UserPoolMiddleware(
    RequestDelegate next,
    RequestAuth auth,
    SystemStore systemStore,
    BillingStore billing,
    DatabaseCatchUp catchUp,
    PeerDiscovery discovery,
    ServerConfig config,
    StrongAuthority strong,
    UserPools pools,
    TimeProvider time,
    ILogger<UserPoolMiddleware> logger)
{
    private const int MaxPools = 100;

    private static readonly TimeSpan OwnerWait = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan OwnerPoll = TimeSpan.FromMilliseconds(50);

    private readonly union PoolLookup(DatabaseInfo, IResult);

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.GetEndpoint()?.Metadata.GetMetadata<UserPoolRoute>() is { } route ? ServeAsync(context, route) : next(context);
    }

    private async Task ServeAsync(HttpContext context, UserPoolRoute route)
    {
        var cancellationToken = context.RequestAborted;
        context.Response.Headers.CacheControl = "no-store";
        var access = await auth.AuthorizeProjectAsync(context, DatabaseAccess.RouteValue(context, "projectId"), cancellationToken);
        if (access is not AuthorizedProjectAccess granted)
        {
            await (access switch
            {
                AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
                AuthorizedProjectAccess => Missing(),
            }).ExecuteAsync(context);
            return;
        }

        var name = DatabaseAccess.RouteValue(context, "pool");
        if (await auth.ResolveCallerAsync(context, cancellationToken) is AuthenticatedApiKey { ReachesProjectDatabases: false } || !PoolNames.IsValid(name))
        {
            await (route.Creates && !PoolNames.IsValid(name)
                ? RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", $"A pool name matches ^[a-z][a-z0-9_]*$ and has at most {PoolNames.MaxLength} characters.")
                : Missing()).ExecuteAsync(context);
            return;
        }

        var project = granted.Project;
        if (route.Grows
            && PlanQuotaHttp.QuotaDenial(
                billing.MarkAssignedPlan(project.OwnerId, project.Id, await billing.CheckStorageQuotaCachedAsync(project.OwnerId, project.Id, cancellationToken)), project.Id, logger) is { } full)
        {
            await RequestAuth.ErrorResult(full.StatusCode, full.Error.Code, full.Error.Message).ExecuteAsync(context);
            return;
        }

        var found = await FindAsync(context, project, name, route.Creates, cancellationToken);
        if (found is not DatabaseInfo database)
        {
            await (found is IResult refused ? refused : Missing()).ExecuteAsync(context);
            return;
        }

        var pool = new PoolContext(project.Id, name, SystemStore.ResolveEngineKey(project.Id, database.Name), database);
        if (route.Creates)
        {
            await WaitForOwnerAsync(database, cancellationToken);
        }

        if (route.OnOwner)
        {
            switch (await strong.RouteAsync(context, database, cancellationToken, route.Reads))
            {
                case StrongForwarded:
                    return;
                case StrongNotServed refused:
                    await refused.Result.ExecuteAsync(context);
                    return;
                case StrongServedHere:
                    break;
            }

            if (await pools.PrepareAsync(pool, cancellationToken) is PoolError unprepared)
            {
                await PoolHttp.Error(context, unprepared).ExecuteAsync(context);
                return;
            }
        }

        context.Features.Set(pool);
        await next(context);
    }

    private async ValueTask WaitForOwnerAsync(DatabaseInfo database, CancellationToken cancellationToken)
    {
        var startedAt = time.GetTimestamp();
        while (await strong.QueueOwnerNodeAsync(database, cancellationToken) is null && time.GetElapsedTime(startedAt) < OwnerWait)
        {
            await Task.Delay(OwnerPoll, time, cancellationToken);
        }
    }

    private async ValueTask<PoolLookup> FindAsync(HttpContext context, ProjectInfo project, string name, bool create, CancellationToken cancellationToken)
    {
        var databaseName = PoolNames.Database(name);
        switch (await catchUp.FindDatabaseAsync(project.Id, databaseName, cancellationToken))
        {
            case DatabaseInfo database:
                return database is { IsStrong: true, IsRegional: false } ? database : new PoolLookup(Missing());
            case PeersUndecided undecided:
                return new PoolLookup(DatabaseCatchUp.Refusal(context, undecided));
            case SystemStorageError error:
                return new PoolLookup(RequestAuth.StorageErrorResult(error.Message));
            case SystemNotFound when create:
                return await CreateAsync(context, project, databaseName, cancellationToken);
            case SystemNotFound:
                return new PoolLookup(Missing());
        }

        return new PoolLookup(Missing());
    }

    private async ValueTask<PoolLookup> CreateAsync(HttpContext context, ProjectInfo project, string databaseName, CancellationToken cancellationToken)
    {
        if (project.IsPlatform)
        {
            return new PoolLookup(RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "platform_record_protected", "The internal platform project has no user pools."));
        }

        if (await ReadProblemAsync(context, cancellationToken) is { } problem)
        {
            return new PoolLookup(RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", problem));
        }

        var asked = context.Request.Query["regions"] is { Count: 1 } values && values[0] is { Length: > 0 } list
            ? list.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            : null;
        var resolved = DatabaseRegions.ResolveRequested(asked, DatabaseRegions.KnownRegions(config, discovery));
        if (resolved is not ResolvedDatabaseRegions { Regions: var regions })
        {
            return new PoolLookup(RequestAuth.ErrorResult(
                StatusCodes.Status400BadRequest, "validation_error", resolved is InvalidDatabaseRegions invalid ? invalid.Message : "regions is invalid."));
        }

        using var gate = await billing.AcquireOwnerQuotaGateAsync(project.OwnerId, cancellationToken);
        var quota = await billing.CheckDatabaseQuotaAsync(project.OwnerId, project.Id, cancellationToken);
        if (PlanQuotaHttp.QuotaDenial(billing.MarkAssignedPlan(project.OwnerId, project.Id, quota), project.Id, logger) is { } denied)
        {
            return new PoolLookup(RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message));
        }

        if (quota is QuotaAvailable plan && PlanLimits.RegionsFor(plan.PlanSlug) is { } limit && regions.Count > limit)
        {
            if (asked is not null)
            {
                return new PoolLookup(PlanQuotaHttp.Exceeded(billing.MarkAssignedPlan(
                    project.OwnerId, project.Id, new PlanLimitExceeded("regions_per_database", plan.PlanSlug, limit, regions.Count))));
            }

            regions = [.. regions.OrderByDescending(region => string.Equals(region, config.Region, StringComparison.OrdinalIgnoreCase)).Take(limit)];
        }

        if (await systemStore.ListUserPoolDatabasesAsync(project.Id, cancellationToken) is ItemPage<DatabaseInfo> { Items.Count: >= MaxPools })
        {
            return new PoolLookup(RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "too_many_user_pools", $"A project has at most {MaxPools} user pools."));
        }

        if (await strong.WhyNotOfferedAsync(regions, DatabaseConsistency.Strong, cancellationToken) is { } reason)
        {
            return new PoolLookup(RequestAuth.ErrorResult(StatusCodes.Status409Conflict, StrongAuthority.NotOfferedCode, reason));
        }

        var created = await systemStore.CreateDatabaseAsync(
            project.Id, databaseName, regions, DatabaseRegions.AllowsRegion(regions, config.Region), cancellationToken, consistency: DatabaseConsistency.Strong, userPool: true);
        return created switch
        {
            DatabaseInfo database => database,
            SystemConflict => await systemStore.GetDatabaseByNameAsync(project.Id, databaseName, cancellationToken) is DatabaseInfo { IsStrong: true, IsRegional: false } existing
                ? existing
                : new PoolLookup(RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "conflict", "This user pool was just created or deleted. Try again.")),
            SystemValidation invalid => new PoolLookup(RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message)),
            SystemStorageError error => new PoolLookup(RequestAuth.StorageErrorResult(error.Message)),
        };
    }

    private static async ValueTask<string?> ReadProblemAsync(HttpContext context, CancellationToken cancellationToken)
    {
        context.Request.EnableBuffering();
        try
        {
            return await JsonSerializer.DeserializeAsync<PoolSettingsInput>(context.Request.Body, ServerJson.Options, cancellationToken) is { } input
                ? PoolRules.Problem(PoolRules.Merge(new PoolSettings(), input), input.Providers)
                : "Send the settings as a JSON object.";
        }
        catch (JsonException)
        {
            return "Send the settings as a JSON object.";
        }
        finally
        {
            context.Request.Body.Position = 0;
        }
    }

    private static IResult Missing() =>
        RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "user_pool_not_found", "This project has no user pool with this name.");
}

internal static class PoolHttp
{
    internal static IResult Error(HttpContext context, PoolError error)
    {
        if (error.RetryAfter is { } wait)
        {
            context.Response.Headers.RetryAfter = Math.Max(1, (long)Math.Ceiling(wait.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        }

        return RequestAuth.ErrorResult(error.Status, error.Code, error.Message);
    }
}

public static class UserPoolServiceCollectionExtensions
{
    public static IServiceCollection AddTerraScaleUserPools(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<PoolPasswords>();
        services.AddSingleton<UserPools>();
        services.AddSingleton<PoolTenantReach>();
        return services;
    }
}
