using System.Text.Json;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Hosting.Metrics;
using TerraScale.Server.Features.Hosting.Observe.Analytics;
using TerraScale.Server.Features.Hosting.Observe.CustomMetrics;
using TerraScale.Server.Features.Hosting.Observe.Errors;
using TerraScale.Server.Features.Hosting.Observe.Symbols;
using TerraScale.Server.Features.Hosting.Observe.Traces;
using TerraScale.Server.Features.Hosting.Queues;
using TerraScale.Server.Features.Hosting.Rooms;
using TerraScale.Server.Features.Hosting.Secrets;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Management;

public sealed partial class AppDeletionService(
    DocumentEngine engine,
    HostingDatabase database,
    AppReleaseStore store,
    IAppBlobs blobs,
    AppSecretStore? secrets = null,
    AppLogStream? logs = null,
    AppRooms? rooms = null,
    AppSymbolStore? symbols = null,
    IEnumerable<IAppCleanupStep>? cleanupSteps = null,
    IServiceProvider? services = null,
    ILogger<AppDeletionService>? logger = null)
{
    private const int BlobPageSize = 500;

    private readonly IAppCleanupStep[] _cleanupSteps = BuildCleanupSteps(engine, database, symbols, cleanupSteps, services);

    public readonly union Outcome(DeletedHostedAppResponse, HostingError);

    public async ValueTask<Outcome> DeleteAsync(AppKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!AppOrigins.IsValidName(key.Name))
        {
            return HostingError.Invalid(
                "Use 1-32 lowercase letters, digits or hyphens. Start with a letter and end with a letter or digit.");
        }

        var loaded = await store.GetAsync(key, cancellationToken).ConfigureAwait(false);
        if (loaded is HostingError loadError)
        {
            return loadError;
        }

        var record = loaded switch
        {
            AppReleaseAppRecord found => found,
            HostingError => throw new InvalidOperationException(),
        };

        var secretsCount = await CountByAppAsync(AppSecretStore.Collection, key.Id, cancellationToken).ConfigureAwait(false);
        var jobsCount = await CountByAppAsync(AppJobStore.Collection, key.Id, cancellationToken).ConfigureAwait(false);
        var ticksCount = await CountByAppAsync(AppTickStore.Collection, key.Id, cancellationToken).ConfigureAwait(false);
        var preCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var collection in CascadedCountCollections)
        {
            preCounts[collection] = await CountByAppAsync(collection, key.Id, cancellationToken).ConfigureAwait(false);
        }

        if (await store.DeleteAsync(record, cancellationToken).ConfigureAwait(false) is HostingError deleteError)
        {
            return deleteError;
        }

        var remainingSecrets = await DeleteSecretRowsAsync(key, cancellationToken).ConfigureAwait(false);
        var remainingJobs = await new CollectionAppCleanupStep("jobs", engine, database, AppJobStore.Collection).DeleteAppAsync(key, cancellationToken).ConfigureAwait(false);
        var remainingTicks = await new CollectionAppCleanupStep("ticks", engine, database, AppTickStore.Collection).DeleteAppAsync(key, cancellationToken).ConfigureAwait(false);

        var cleanupCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < _cleanupSteps.Length; i++)
        {
            var step = _cleanupSteps[i];
            try
            {
                var deleted = await step.DeleteAppAsync(key, cancellationToken).ConfigureAwait(false);
                if (preCounts.TryGetValue(step.Name, out var before) && before > deleted)
                {
                    deleted = before;
                }

                cleanupCounts[step.Name] = deleted;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (logger is not null)
                {
                    LogCleanupStepFailed(logger, step.Name, key.ProjectId, key.Name, ex);
                }
            }
        }

        var blobsDeleted = await DeleteAllBlobsAsync(key, cancellationToken).ConfigureAwait(false);
        var roomsClosed = CloseRooms(key);
        logs?.Clear(key);

        return new DeletedHostedAppResponse(
            key.Name,
            key.Name,
            blobsDeleted,
            Math.Max(secretsCount, remainingSecrets),
            Math.Max(jobsCount, remainingJobs),
            Math.Max(ticksCount, remainingTicks),
            roomsClosed,
            cleanupCounts);
    }

    private static readonly string[] CascadedCountCollections =
    [
        AppSymbolStore.Collection,
        AppAlertRuleStore.Collection,
        AppAlertStateStore.Collection,
        AppErrorIssueStore.Collection,
        AppErrorAlertRuleStore.Collection,
        AppErrorAlertStateStore.Collection,
    ];

    private static IAppCleanupStep[] BuildCleanupSteps(
        DocumentEngine engine,
        HostingDatabase database,
        AppSymbolStore? symbols,
        IEnumerable<IAppCleanupStep>? registered,
        IServiceProvider? services)
    {
        var steps = new List<IAppCleanupStep>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(IAppCleanupStep step)
        {
            if (seen.Add(step.Name))
            {
                steps.Add(step);
            }
        }

        if (registered is not null)
        {
            foreach (var step in registered)
            {
                Add(step);
            }
        }

        var resolvedSymbols = symbols ?? services?.GetService<AppSymbolStore>();
        if (resolvedSymbols is not null)
        {
            Add(new DelegateAppCleanupStep(
                AppSymbolStore.Collection,
                async (key, ct) => await resolvedSymbols.DeleteAppAsync(key, ct).ConfigureAwait(false) is HostingSuccess ? 1 : 0));
        }

        Add(new CollectionAppCleanupStep(AppSecretStore.PreviewCollection, engine, database, AppSecretStore.PreviewCollection));
        if (services?.GetService<GitHub.GitHubTrustStore>() is { } trusts)
        {
            Add(new DelegateAppCleanupStep("github_trusts", trusts.DeleteAppAsync));
        }

        Add(new CollectionAppCleanupStep(AppAlertRuleStore.Collection, engine, database, AppAlertRuleStore.Collection));
        Add(new CollectionAppCleanupStep(AppAlertStateStore.Collection, engine, database, AppAlertStateStore.Collection));
        Add(new CollectionAppCleanupStep(AppErrorIssueStore.Collection, engine, database, AppErrorIssueStore.Collection));
        Add(new CollectionAppCleanupStep(AppErrorAlertRuleStore.Collection, engine, database, AppErrorAlertRuleStore.Collection));
        Add(new CollectionAppCleanupStep(AppErrorAlertStateStore.Collection, engine, database, AppErrorAlertStateStore.Collection));

        if (services?.GetService<AppErrorStore>() is { } errorStore)
        {
            Add(new DelegateAppCleanupStep("error_store", errorStore.DeleteAppAsync));
        }

        if (services?.GetService<AppAnalyticsStore>() is { } analyticsStore)
        {
            Add(new DelegateAppCleanupStep("analytics_store", async (key, ct) =>
            {
                await analyticsStore.DeleteAppAsync(key, ct).ConfigureAwait(false);
                return 0;
            }));
        }

        if (services?.GetService<AppTraceStore>() is { } traceStore)
        {
            Add(new DelegateAppCleanupStep("trace_store", async (key, ct) =>
                await traceStore.DeleteAppAsync(key, ct).ConfigureAwait(false) switch
                {
                    AppTraceFlushed flushed => flushed.Removed,
                    AppTraceStorageFailure => 0,
                }));
        }

        if (services?.GetService<CustomMetricsStore>() is { } customMetricsStore)
        {
            Add(new DelegateAppCleanupStep("custom_metrics_store", async (key, ct) =>
                await customMetricsStore.DeleteAppAsync(key, ct).ConfigureAwait(false) switch
                {
                    CustomMetricsFlushed flushed => flushed.Buckets,
                    CustomMetricsStorageFailure => 0,
                }));
        }

        return steps.ToArray();
    }

    private async ValueTask<int> CountByAppAsync(string collection, string appId, CancellationToken cancellationToken)
    {
        var where = new FilterNode(FilterOperator.Eq, "app_id", JsonSerializer.SerializeToElement(appId, HostingJson.Options));
        return await engine.CountDocumentsAsync(database.DatabaseKey, collection, where, cancellationToken).ConfigureAwait(false) switch
        {
            long count => (int)Math.Min(count, int.MaxValue),
            CollectionNotFound or EngineValidationFailure or StorageFailure => 0,
        };
    }

    private async ValueTask<int> DeleteSecretRowsAsync(AppKey key, CancellationToken cancellationToken)
    {
        var deleted = 0;
        if (secrets is not null)
        {
            var listed = await secrets.ListAsync(key, cancellationToken).ConfigureAwait(false);
            if (listed is AppSecretListResponse list)
            {
                for (var i = 0; i < list.Items.Count; i++)
                {
                    if (await secrets.DeleteAsync(key, list.Items[i].Name, cancellationToken).ConfigureAwait(false) is AppSecretDeletedResponse)
                    {
                        deleted++;
                    }
                }
            }
        }

        return Math.Max(deleted, await new CollectionAppCleanupStep("secrets", engine, database, AppSecretStore.Collection).DeleteAppAsync(key, cancellationToken).ConfigureAwait(false));
    }

    private async ValueTask<int> DeleteAllBlobsAsync(AppKey key, CancellationToken cancellationToken)
    {
        var deleted = 0;
        var toDelete = new List<string>();
        string? cursor = null;

        do
        {
            var listed = await blobs.ListAsync(key, BlobPageSize, cursor, cancellationToken).ConfigureAwait(false);
            if (listed is not AppBlobPage page)
            {
                if (logger is not null)
                {
                    LogBlobCleanupIncomplete(logger, key.ProjectId, key.Name);
                }
                break;
            }

            for (var i = 0; i < page.Items.Count; i++)
            {
                toDelete.Add(page.Items[i].Sha256);
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);

        for (var i = 0; i < toDelete.Count; i++)
        {
            var removed = await blobs.DeleteAsync(key, toDelete[i], CancellationToken.None).ConfigureAwait(false);
            if (removed is HostingSuccess)
            {
                deleted++;
            }
            else if (removed is HostingError { Status: not 404 } && logger is not null)
            {
                LogBlobCleanupIncomplete(logger, key.ProjectId, key.Name);
            }
        }

        return deleted;
    }

    private int CloseRooms(AppKey key)
    {
        if (rooms is null)
        {
            return 0;
        }

        var count = rooms.RoomCount(key);
        return count;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Blob cleanup during deletion was incomplete for project {ProjectId} app {AppName}.")]
    private static partial void LogBlobCleanupIncomplete(ILogger logger, string projectId, string appName);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cleanup step {Step} failed during deletion of project {ProjectId} app {AppName}.")]
    private static partial void LogCleanupStepFailed(ILogger logger, string step, string projectId, string appName, Exception exception);
}

public sealed class ListHostedAppsEndpoint(RequestAuth auth, AppReleaseService? releases = null)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/apps");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("List apps");
        Description("Lists the project's hosted apps and their releases. Requires the apps:read scope for API keys.");
        Produces<HostedReleaseAppList>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (releases is null)
        {
            return ValueTask.FromResult(AppEndpointSupport.Disabled());
        }

        return AppManagementSupport.WithProjectAsync(HttpContext, auth, async projectId =>
            await releases.ListAsync(projectId, cancellationToken).ConfigureAwait(false) switch
            {
                HostedReleaseAppList list => Results.Json(list, HostingJson.Options),
                HostingError error => AppEndpointSupport.Error(error),
            }, cancellationToken);
    }
}

public sealed class GetHostedAppEndpoint(RequestAuth auth, AppReleaseService? releases = null)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/apps/{app}");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Get app");
        Description("Returns an app's URL, active release version and release history. Requires the apps:read scope for API keys.");
        Produces<HostedReleaseAppInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (releases is null)
        {
            return ValueTask.FromResult(AppEndpointSupport.Disabled());
        }

        return AppManagementSupport.WithProjectAsync(HttpContext, auth, async projectId =>
        {
            var key = new AppKey(projectId, DatabaseAccess.RouteValue(HttpContext, "app"));
            return await releases.GetAsync(key, cancellationToken).ConfigureAwait(false) switch
            {
                HostedReleaseAppInfo info => Results.Json(info, HostingJson.Options),
                HostingError error => AppEndpointSupport.Error(error),
            };
        }, cancellationToken);
    }
}

public sealed class RollbackHostedAppEndpoint(RequestAuth auth, Replication.FleetKeyAccess fleet, AuditStore audit, AppReleaseService? releases = null)
    : Endpoint<RollbackAppRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/apps/{app}/rollback");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Roll back app");
        Description("Activates the requested release or the previous release when no version is specified. Requires Admin, or apps:deploy for API keys.");
        Produces<HostedReleaseAppInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(RollbackAppRequest request, CancellationToken cancellationToken)
    {
        if (releases is null)
        {
            return ValueTask.FromResult(AppEndpointSupport.Disabled());
        }

        return AppManagementSupport.WithProjectAsync(HttpContext, auth, async projectId =>
        {
            var key = new AppKey(projectId, DatabaseAccess.RouteValue(HttpContext, "app"));
            if (await fleet.CheckAppUpgradeAsync(HttpContext) is { } blocked)
            {
                return blocked;
            }

            var access = await Abuse.AppDeploymentAccess.AuthorizeAsync(auth, HttpContext, key.Name, cancellationToken).ConfigureAwait(false);
            if (access is AccessDenied denied)
            {
                return AppEndpointSupport.Denied(denied);
            }

            return await releases.RollbackAsync(key, request, cancellationToken).ConfigureAwait(false) switch
            {
                HostedReleaseAppInfo info => await audit.RecordedAsync(
                    HttpContext,
                    Results.Json(info, HostingJson.Options),
                    key.ProjectId,
                    AuditActions.AppRolledBack,
                    AuditTargets.App,
                    key.Name,
                    AuditStore.Details(("version", info.Version))).ConfigureAwait(false),
                HostingError error => AppEndpointSupport.Error(error),
            };
        }, cancellationToken);
    }
}

public sealed class DeleteHostedAppEndpoint(RequestAuth auth, AuditStore audit, AppDeletionService? deletions = null)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/apps/{app}");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Delete app");
        Description("Deletes the app, its releases, secrets, scheduled jobs, cron ticks, managed blobs, in-memory logs and active rooms. Customer databases and buckets are never deleted. Requires Admin, or apps:deploy for API keys.");
        Produces<DeletedHostedAppResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (deletions is null)
        {
            return ValueTask.FromResult(AppEndpointSupport.Disabled());
        }

        return AppManagementSupport.WithProjectAsync(HttpContext, auth, async projectId =>
        {
            var key = new AppKey(projectId, DatabaseAccess.RouteValue(HttpContext, "app"));
            return await deletions.DeleteAsync(key, cancellationToken).ConfigureAwait(false) switch
            {
                DeletedHostedAppResponse deleted => await audit.RecordedAsync(
                    HttpContext,
                    Results.Json(deleted, HostingJson.Options),
                    key.ProjectId,
                    AuditActions.AppDeleted,
                    AuditTargets.App,
                    key.Name).ConfigureAwait(false),
                HostingError error => AppEndpointSupport.Error(error),
            };
        }, cancellationToken);
    }
}
