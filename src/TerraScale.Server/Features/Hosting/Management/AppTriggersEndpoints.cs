using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.OpenApi;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Hosting.Background;
using TerraScale.Server.Features.Hosting.Identity;
using TerraScale.Server.Features.Hosting.Queues;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Management;

public sealed class GetAppTriggersEndpoint(
    RequestAuth auth,
    DocumentEngine? engine = null,
    HostingDatabase? database = null,
    SystemStore? system = null,
    ServerConfig? config = null,
    AppReleaseStore? releases = null,
    ResolveAppLimits? resolveLimits = null,
    TimeProvider? time = null)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/apps/{app}/triggers");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("List app triggers");
        Description("Lists the app's manifest crons (with last and next run times) and queues (with waiting, running and dead message counts). Requires Viewer, or apps:read for API keys.");
        Produces<AppTriggersResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (releases is null || resolveLimits is null || engine is null || database is null || system is null || config is null || time is null)
        {
            return ValueTask.FromResult(AppEndpointSupport.Disabled());
        }

        return AppManagementSupport.WithAppAsync(HttpContext, auth, releases, async (key, record) =>
        {
            var manifestResult = await AppManagementSupport.LoadActiveManifestAsync(record, resolveLimits, cancellationToken).ConfigureAwait(false);
            var loaded = AppManagementSupport.Unwrap(manifestResult);
            if (loaded.Manifest is not { } manifest)
            {
                return AppEndpointSupport.Error(loaded.Error!);
            }

            var now = time.GetUtcNow();
            var crons = new AppCronTriggerItem[manifest.Crons.Count];
            for (var i = 0; i < manifest.Crons.Count; i++)
            {
                var cron = manifest.Crons[i];
                var nextRun = CronSchedule.Parse(cron.Schedule, cron.Timezone) switch
                {
                    CronSchedule parsed => parsed.Next(now),
                    HostingError => null,
                };
                var lastRun = await LoadLastTickAsync(engine, database, key, cron.Name, cancellationToken).ConfigureAwait(false);
                crons[i] = new AppCronTriggerItem(cron.Name, cron.Schedule, cron.Timezone, cron.Export, lastRun, nextRun);
            }

            var queues = new AppQueueTriggerItem[manifest.Queues.Count];
            for (var i = 0; i < manifest.Queues.Count; i++)
            {
                var queue = manifest.Queues[i];
                var db = await AppManagementSupport.ResolveBoundDatabaseAsync(system, config, key, manifest, queue.Database, cancellationToken).ConfigureAwait(false);
                if (db is null)
                {
                    queues[i] = new AppQueueTriggerItem(queue.Name, queue.Database, queue.Export, queue.MaxAttempts, queue.Concurrency, false, 0, 0, 0);
                    continue;
                }

                var dbKey = SystemStore.ProjectDbKey(key.ProjectId, db.Name);
                var waiting = await CountQueueStateAsync(engine, dbKey, queue.Name, AppQueueFormat.Ready, cancellationToken).ConfigureAwait(false);
                var running = await CountQueueStateAsync(engine, dbKey, queue.Name, AppQueueFormat.Leased, cancellationToken).ConfigureAwait(false);
                var dead = await CountQueueStateAsync(engine, dbKey, queue.Name, AppQueueFormat.Dead, cancellationToken).ConfigureAwait(false);
                queues[i] = new AppQueueTriggerItem(queue.Name, queue.Database, queue.Export, queue.MaxAttempts, queue.Concurrency, true, waiting, running, dead);
            }

            return Results.Json(new AppTriggersResponse(record.Version, crons, queues), HostingJson.Options);
        }, cancellationToken);
    }

    private static async ValueTask<AppCronLastRun?> LoadLastTickAsync(
        DocumentEngine engine,
        HostingDatabase database,
        AppKey key,
        string cronName,
        CancellationToken cancellationToken)
    {
        var where = new FilterNode(
            FilterOperator.And,
            Children:
            [
                new FilterNode(FilterOperator.Eq, "app_id", JsonSerializer.SerializeToElement(key.Id, HostingJson.Options)),
                new FilterNode(FilterOperator.Eq, "cron", JsonSerializer.SerializeToElement(cronName, HostingJson.Options)),
            ]);
        var query = new QueryRequest(
            Where: where,
            Sort: [new SortSpec("slot_at", SortDirection.Desc)],
            Limit: 1,
            IncludeTotal: false);
        var result = await engine.QueryAsync(database.DatabaseKey, AppTickStore.Collection, query, cancellationToken).ConfigureAwait(false);
        if (result is not QueryResponse page || page.Items.Count == 0)
        {
            return null;
        }

        var doc = page.Items[0];
        var data = doc.Data;
        var slotMs = ReadLong(data, "slot_at");
        var state = ReadString(data, "state") ?? string.Empty;
        var attempts = (int)ReadLong(data, "attempts");
        var finishedMs = data.TryGetValue("finished_at", out var fin) && fin.ValueKind == JsonValueKind.Number && fin.TryGetInt64(out var f) ? f : (long?)null;
        var lastError = ReadString(data, "last_error");
        return new AppCronLastRun(
            doc.Id,
            DateTimeOffset.FromUnixTimeMilliseconds(slotMs),
            state,
            attempts,
            finishedMs is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null,
            lastError);
    }

    private static async ValueTask<long> CountQueueStateAsync(
        DocumentEngine engine,
        string engineKey,
        string queueName,
        string state,
        CancellationToken cancellationToken)
    {
        var where = new FilterNode(
            FilterOperator.And,
            Children:
            [
                new FilterNode(FilterOperator.Eq, AppQueueFormat.Queue, JsonSerializer.SerializeToElement(queueName, HostingJson.Options)),
                new FilterNode(FilterOperator.Eq, AppQueueFormat.State, JsonSerializer.SerializeToElement(state, HostingJson.Options)),
            ]);
        return await engine.CountDocumentsAsync(engineKey, AppQueueFormat.Collection, where, cancellationToken).ConfigureAwait(false) switch
        {
            long count => count,
            CollectionNotFound or EngineValidationFailure or StorageFailure => 0,
        };
    }

    private static string? ReadString(IReadOnlyDictionary<string, JsonElement> data, string field) =>
        data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static long ReadLong(IReadOnlyDictionary<string, JsonElement> data, string field) =>
        data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var v) ? v : 0;
}

internal sealed class RunAppCronEndpoint(
    RequestAuth auth,
    AuditStore audit,
    AppReleaseStore? releases = null,
    ResolveAppLimits? resolveLimits = null,
    IBackgroundInvoker? invoker = null,
    IBackgroundTenancy? tenancy = null,
    AppTenants? tenants = null,
    AppTickStore? ticks = null,
    ReplicationConfig? replication = null,
    TimeProvider? time = null)
    : Endpoint<RunAppCronRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/apps/{app}/crons/{cron}/run");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Run app cron now");
        Description("Runs the named cron immediately. When tenancy is required, provide tenantId to run for one eligible tenant or omit it to run for every eligible tenant. Each run records its own tick. Requires Admin, or apps:invoke for API keys.");
        Produces<RunAppCronResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status502BadGateway);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
        Produces<ApiError>(StatusCodes.Status504GatewayTimeout);
    }

    public override ValueTask<IResult> HandleAsync(RunAppCronRequest? request, CancellationToken cancellationToken)
    {
        if (releases is null || resolveLimits is null || invoker is null || time is null)
        {
            return ValueTask.FromResult(AppEndpointSupport.Disabled());
        }

        return AppManagementSupport.WithAppAsync(HttpContext, auth, releases, async (key, record) =>
        {
            var cronName = DatabaseAccess.RouteValue(HttpContext, "cron");
            var manifestResult = await AppManagementSupport.LoadActiveManifestAsync(record, resolveLimits, cancellationToken).ConfigureAwait(false);
            var loaded = AppManagementSupport.Unwrap(manifestResult);
            if (loaded.Manifest is not { } manifest)
            {
                return AppEndpointSupport.Error(loaded.Error!);
            }

            var cron = manifest.Crons.FirstOrDefault(c => string.Equals(c.Name, cronName, StringComparison.Ordinal));
            if (cron is null)
            {
                return AppManagementSupport.NotFound("cron_not_found", $"Cron '{cronName}' is not declared in the active release manifest.");
            }

            var active = record.Releases[0];
            if (active.ModuleSha256 is null)
            {
                return AppManagementSupport.Conflict("needs_redeploy", "This app must be redeployed before running crons.");
            }

            var now = time.GetUtcNow();
            var scheduledAt = request?.ScheduledAt ?? now;
            var owner = replication?.NodeId ?? Environment.MachineName;
            var timeout = TimeSpan.FromMilliseconds(manifest.Limits.TimeoutMs);
            var requestedTenantId = request?.TenantId;
            var isMultiTenantRun = requestedTenantId is null && manifest.Tenancy is { Required: true };
            IReadOnlyList<AppTenant?> targets;
            if (requestedTenantId is not null)
            {
                if (manifest.Tenancy is not { Required: true } requiredBinding)
                {
                    return AppManagementSupport.BadRequest("This app does not require a tenant for cron runs.");
                }

                if (!Identifiers.IsValidDocumentId(requestedTenantId))
                {
                    return AppManagementSupport.BadRequest("Provide a valid tenant ID.");
                }

                if (tenants is null || tenancy is null)
                {
                    return AppEndpointSupport.Disabled();
                }

                var foundTenant = await tenants.FromIdAsync(key.ProjectId, requestedTenantId, cancellationToken).ConfigureAwait(false);
                var (resolvedTenant, tenantError) = ResolveCronTenant(foundTenant);
                if (resolvedTenant is null)
                {
                    return tenantError!;
                }

                if (!await tenancy.IsAllowedAsync(key, requiredBinding, resolvedTenant, cancellationToken).ConfigureAwait(false))
                {
                    return RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "tenant_access_revoked", "Tenant is not active or does not have the required feature enabled.");
                }

                targets = [resolvedTenant];
            }
            else if (manifest.Tenancy is { Required: true } binding)
            {
                if (tenancy is null)
                {
                    return AppEndpointSupport.Disabled();
                }

                targets = await tenancy.ListActiveTenantsWithFeatureAsync(key, binding, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                targets = [null];
            }

            RunAppCronResponse? summary = null;
            HostingError? firstFailure = null;
            var ran = 0;
            var failed = 0;
            var total = Stopwatch.StartNew();
            foreach (var tenant in targets)
            {
                if (requestedTenantId is null
                    && tenant is not null
                    && manifest.Tenancy is { } required
                    && !await tenancy!.IsAllowedAsync(key, required, tenant, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }

                var tickId = AppTickStore.TickId(key, cron.Name, scheduledAt, tenant?.Id);
                string? leaseToken = null;

                if (ticks is not null)
                {
                    var lease = TimeSpan.FromSeconds(Math.Max(60, Math.Ceiling(timeout.TotalSeconds) + 30));
                    var claimed = await ticks.ClaimAsync(key, cron.Name, scheduledAt, lease, owner, maxAttempts: 1, tenantId: tenant?.Id, cancellationToken: cancellationToken).ConfigureAwait(false);
                    switch (claimed)
                    {
                        case AppTickClaimed won:
                            tickId = won.Tick.Id;
                            leaseToken = won.Tick.LeaseToken;
                            break;
                        case AppTickAlreadyClaimed:
                            if (isMultiTenantRun)
                            {
                                continue;
                            }

                            return AppManagementSupport.Conflict("tick_already_claimed", "A tick for that cron and scheduled time already exists.");
                        case AppTickExhausted:
                            if (isMultiTenantRun)
                            {
                                continue;
                            }

                            return AppManagementSupport.Conflict("tick_exhausted", "That cron tick has already exhausted its attempts.");
                        case HostFailure failure:
                            if (isMultiTenantRun)
                            {
                                failed++;
                                firstFailure ??= AppManagementSupport.MapHostFailure(failure);
                                continue;
                            }

                            return AppEndpointSupport.Error(AppManagementSupport.MapHostFailure(failure));
                    }
                }

                var meta = JsonSerializer.SerializeToElement(
                    new
                    {
                        name = cron.Name,
                        scheduledAt = scheduledAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                        attempt = 1,
                        tenant,
                    },
                    HostingJson.Options);
                var watch = Stopwatch.StartNew();
                var callResult = await invoker.InvokeCurrentAsync(key, AppTrigger.Cron, null, tenant, new AppCall(cron.Export, meta), cancellationToken).ConfigureAwait(false);
                watch.Stop();
                var durationMs = (int)Math.Min(int.MaxValue, watch.ElapsedMilliseconds);

                var status = StatusCodes.Status500InternalServerError;
                string? errorCode = "cron_failed";
                HostingError? failureError = null;
                switch (callResult)
                {
                    case AppCallOutput output:
                        status = output.Meta.ValueKind == JsonValueKind.Object
                            && output.Meta.TryGetProperty("status", out var statusEl)
                            && statusEl.TryGetInt32(out var parsedStatus)
                            && parsedStatus is >= 100 and <= 599
                                ? parsedStatus
                                : StatusCodes.Status200OK;
                        errorCode = status >= 400 ? "cron_failed" : null;
                        break;
                    case HostingError err:
                        status = err.Status;
                        errorCode = err.Code;
                        failureError = err;
                        break;
                }

                if (ticks is not null && leaseToken is not null)
                {
                    if (errorCode is null)
                    {
                        _ = await ticks.CompleteAsync(tickId, leaseToken, CancellationToken.None).ConfigureAwait(false);
                    }
                    else
                    {
                        _ = await ticks.FailAsync(tickId, leaseToken, errorCode, CancellationToken.None).ConfigureAwait(false);
                    }
                }

                ran++;
                if (errorCode is not null)
                {
                    failed++;
                }

                firstFailure ??= failureError;
                if (summary is null || (summary.ErrorCode is null && errorCode is not null))
                {
                    summary = new RunAppCronResponse(cron.Name, cron.Export, tickId, scheduledAt, status, durationMs, active.Version, errorCode, ran, failed);
                }
            }

            var elapsedMs = (int)Math.Min(int.MaxValue, total.ElapsedMilliseconds);
            var response = summary is null
                ? new RunAppCronResponse(cron.Name, cron.Export, string.Empty, scheduledAt, StatusCodes.Status200OK, elapsedMs, active.Version, firstFailure?.Code, ran, failed)
                : summary with { DurationMs = elapsedMs, Ran = ran, Failed = failed };
            var result = !isMultiTenantRun && firstFailure is not null
                ? AppEndpointSupport.Error(firstFailure)
                : Results.Json(response, HostingJson.Options);
            return await audit.RecordedAsync(
                HttpContext,
                result,
                key.ProjectId,
                AppManagementAuditActions.AppCronTriggered,
                AuditTargets.App,
                key.Name,
                AuditStore.Details(
                    ("cron", cron.Name),
                    ("tick_id", response.TickId),
                    ("ran", ran.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    ("failed", failed.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    ("status", response.Status.ToString(System.Globalization.CultureInfo.InvariantCulture)))).ConfigureAwait(false);
        }, cancellationToken);
    }

    private static (AppTenant? Tenant, IResult? Error) ResolveCronTenant(AppTenantResult result) => result switch
    {
        AppTenant tenant => (tenant, null),
        AppTenantMissing => (null, AppManagementSupport.NotFound("tenant_not_found", "Tenant was not found.")),
        HostingError error => (null, AppEndpointSupport.Error(error)),
    };
}

public sealed class RetryAppQueueMessageEndpoint(
    RequestAuth auth,
    AuditStore audit,
    DocumentEngine? engine = null,
    SystemStore? system = null,
    ServerConfig? config = null,
    AppReleaseStore? releases = null,
    ResolveAppLimits? resolveLimits = null,
    TimeProvider? time = null)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/apps/{app}/queues/{queue}/messages/{id}/retry");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Retry a dead queue message");
        Description("Moves a dead-lettered message in the queue's bound project database back to ready state with attempts reset to 0. Requires Admin, or apps:invoke for API keys.");
        Produces<RetryAppQueueMessageResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (releases is null || resolveLimits is null || engine is null || system is null || config is null || time is null)
        {
            return ValueTask.FromResult(AppEndpointSupport.Disabled());
        }

        return AppManagementSupport.WithAppAsync(HttpContext, auth, releases, async (key, record) =>
        {
            var queueName = DatabaseAccess.RouteValue(HttpContext, "queue");
            var messageId = DatabaseAccess.RouteValue(HttpContext, "id");
            if (!AppQueueFormat.IsValidQueueName(queueName) || !Identifiers.IsValidDocumentId(messageId))
            {
                return AppManagementSupport.BadRequest("Queue name or message id is invalid.");
            }

            var manifestResult = await AppManagementSupport.LoadActiveManifestAsync(record, resolveLimits, cancellationToken).ConfigureAwait(false);
            var loaded = AppManagementSupport.Unwrap(manifestResult);
            if (loaded.Manifest is not { } manifest)
            {
                return AppEndpointSupport.Error(loaded.Error!);
            }

            var queueBinding = manifest.Queues.FirstOrDefault(q => string.Equals(q.Name, queueName, StringComparison.Ordinal));
            if (queueBinding is null)
            {
                return AppManagementSupport.NotFound("queue_not_found", $"Queue '{queueName}' is not declared in the active release manifest.");
            }

            var db = await AppManagementSupport.ResolveBoundDatabaseAsync(system, config, key, manifest, queueBinding.Database, cancellationToken).ConfigureAwait(false);
            if (db is null)
            {
                return RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "database_unavailable", "The queue database is unavailable in this region.");
            }

            var dbKey = SystemStore.ProjectDbKey(key.ProjectId, db.Name);
            var existing = await engine.GetDocumentAsync(dbKey, AppQueueFormat.Collection, messageId, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (existing is not StoredDocument doc)
            {
                return existing switch
                {
                    DocumentNotFound or CollectionNotFound => AppManagementSupport.NotFound("message_not_found", "The queue message was not found."),
                    EngineValidationFailure => AppManagementSupport.BadRequest("Message id is invalid."),
                    StorageFailure => AppEndpointSupport.Error(HostingError.Storage()),
                    StoredDocument => AppEndpointSupport.Error(HostingError.Failed()),
                };
            }

            if (!AppQueueRecord.TryRead(doc, out var message) || !string.Equals(message.Queue, queueName, StringComparison.Ordinal))
            {
                return AppManagementSupport.NotFound("message_not_found", "The queue message was not found.");
            }

            if (!string.Equals(message.State, AppQueueFormat.Dead, StringComparison.Ordinal))
            {
                return AppManagementSupport.Conflict("queue_message_not_dead", "Only dead messages can be retried.");
            }

            var nowMs = time.GetUtcNow().ToUnixTimeMilliseconds();
            var patch = new JsonObject
            {
                [AppQueueFormat.State] = AppQueueFormat.Ready,
                [AppQueueFormat.Attempts] = 0,
                [AppQueueFormat.VisibleAt] = nowMs,
                [AppQueueFormat.UnsetKey] = new JsonArray(
                    AppQueueFormat.LeaseOwner,
                    AppQueueFormat.LeaseId,
                    AppQueueFormat.DeadReason,
                    AppQueueFormat.FinishedAt),
            };
            var updated = await engine.UpdateDocumentConditionalAsync(
                dbKey,
                AppQueueFormat.Collection,
                messageId,
                JsonSerializer.SerializeToElement(patch),
                partial: true,
                doc.UpdatedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                cancellationToken).ConfigureAwait(false);

            return updated switch
            {
                StoredDocument => await audit.RecordedAsync(
                    HttpContext,
                    Results.Json(
                        new RetryAppQueueMessageResponse(
                            queueName,
                            messageId,
                            AppQueueFormat.Ready,
                            0,
                            message.MaxAttempts,
                            DateTimeOffset.FromUnixTimeMilliseconds(nowMs)),
                        HostingJson.Options),
                    key.ProjectId,
                    AppManagementAuditActions.AppQueueMessageRetried,
                    AuditTargets.App,
                    key.Name,
                    AuditStore.Details(("queue", queueName), ("message_id", messageId))).ConfigureAwait(false),
                PreconditionFailed or DocumentNotFound => AppManagementSupport.Conflict("app_conflict", "The message changed while retrying. Refresh and try again."),
                EngineValidationFailure => AppManagementSupport.BadRequest("Could not retry the queue message."),
                UniqueConstraintFailure or ForeignKeyFailure or CollectionNotFound or StorageFailure => AppEndpointSupport.Error(HostingError.Storage()),
            };
        }, cancellationToken);
    }
}

public sealed class ListAppJobsEndpoint(
    RequestAuth auth,
    DocumentEngine? engine = null,
    HostingDatabase? database = null,
    AppReleaseStore? releases = null)
    : EndpointWithoutRequest<IResult>
{
    private const int DefaultLimit = 50;
    private const int MaxLimit = 200;

    public override void Configure()
    {
        Get("/projects/{projectId}/apps/{app}/jobs");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("List app jobs");
        Description("Lists scheduled, running and finished jobs for an app with cursor pagination. Job payloads are omitted. Requires Viewer, or apps:read for API keys.");
        QueryParameter("state", "Optional filter: scheduled, running, succeeded, failed or cancelled.", JsonSchemaType.String);
        QueryParameter("limit", "Optional page size (1-200, default 50).", JsonSchemaType.Integer);
        QueryParameter("cursor", CursorPagination.CursorDescription, JsonSchemaType.String);
        Produces<AppJobListResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (releases is null || engine is null || database is null)
        {
            return ValueTask.FromResult(AppEndpointSupport.Disabled());
        }

        return AppManagementSupport.WithAppAsync(HttpContext, auth, releases, async (key, _) =>
        {
            var limit = DefaultLimit;
            var rawLimit = HttpContext.Request.Query["limit"];
            if (rawLimit.Count > 1 || (rawLimit.Count == 1
                && (!int.TryParse(rawLimit[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out limit)
                    || limit is < 1 or > MaxLimit)))
            {
                return AppManagementSupport.BadRequest($"limit must be an integer between 1 and {MaxLimit}.");
            }

            var rawState = HttpContext.Request.Query["state"].ToString();
            string? state = string.IsNullOrEmpty(rawState) ? null : rawState;
            if (state is not null && !AppJobStates.All.Contains(state, StringComparer.Ordinal))
            {
                return AppManagementSupport.BadRequest("state must be scheduled, running, succeeded, failed or cancelled.");
            }

            var rawCursor = HttpContext.Request.Query["cursor"].ToString();
            var cursor = string.IsNullOrEmpty(rawCursor) ? null : rawCursor;

            var filters = new List<FilterNode>(2)
            {
                new(FilterOperator.Eq, "app_id", JsonSerializer.SerializeToElement(key.Id, HostingJson.Options)),
            };
            if (state is not null)
            {
                filters.Add(new FilterNode(FilterOperator.Eq, "state", JsonSerializer.SerializeToElement(state, HostingJson.Options)));
            }

            var where = filters.Count == 1 ? filters[0] : new FilterNode(FilterOperator.And, Children: filters);
            var query = new QueryRequest(
                Where: where,
                Sort: [new SortSpec("id", SortDirection.Desc)],
                Limit: limit,
                Cursor: cursor,
                IncludeTotal: false);

            var result = await engine.QueryAsync(database.DatabaseKey, AppJobStore.Collection, query, cancellationToken).ConfigureAwait(false);
            return result switch
            {
                QueryResponse page => Results.Json(
                    new AppJobListResponse(page.Items.Select(ToSummary).Where(static item => item is not null).Cast<AppJobSummary>().ToArray(), page.NextCursor),
                    HostingJson.Options),
                CollectionNotFound => Results.Json(new AppJobListResponse([], null), HostingJson.Options),
                EngineValidationFailure => AppManagementSupport.BadRequest("Invalid job query or cursor."),
                StorageFailure => AppEndpointSupport.Error(HostingError.Storage()),
            };
        }, cancellationToken);
    }

    private static AppJobSummary? ToSummary(StoredDocument doc)
    {
        var data = doc.Data;
        if (ReadString(data, "export") is not { } export
            || ReadString(data, "state") is not { } state
            || !TryReadLong(data, "due_at", out var dueAtMs))
        {
            return null;
        }

        return new AppJobSummary(
            doc.Id,
            export,
            state,
            TryReadLong(data, "attempts", out var attempts) ? (int)attempts : 0,
            TryReadLong(data, "max_attempts", out var maxAttempts) ? (int)maxAttempts : 0,
            DateTimeOffset.FromUnixTimeMilliseconds(dueAtMs),
            TryReadLong(data, "lease_until", out var leaseMs) ? DateTimeOffset.FromUnixTimeMilliseconds(leaseMs) : null,
            ReadString(data, "dedupe"),
            ReadString(data, "last_error"),
            doc.CreatedAt,
            doc.UpdatedAt,
            TryReadLong(data, "finished_at", out var finishedMs) ? DateTimeOffset.FromUnixTimeMilliseconds(finishedMs) : null);
    }

    private static string? ReadString(IReadOnlyDictionary<string, JsonElement> data, string field) =>
        data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static bool TryReadLong(IReadOnlyDictionary<string, JsonElement> data, string field, out long value)
    {
        if (data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out value))
        {
            return true;
        }

        value = 0;
        return false;
    }
}

public sealed class CancelAppJobEndpoint(
    RequestAuth auth,
    AuditStore audit,
    AppReleaseStore? releases = null,
    AppJobStore? jobs = null)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/apps/{app}/jobs/{id}/cancel");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Cancel an app job");
        Description("Cancels a scheduled or running job belonging to the app. Already-cancelled jobs succeed idempotently. Requires Admin, or apps:invoke for API keys.");
        Produces<CancelAppJobResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (releases is null || jobs is null)
        {
            return ValueTask.FromResult(AppEndpointSupport.Disabled());
        }

        return AppManagementSupport.WithAppAsync(HttpContext, auth, releases, async (key, _) =>
        {
            var jobId = DatabaseAccess.RouteValue(HttpContext, "id");
            var outcome = await jobs.CancelAsync(key, jobId, cancellationToken: cancellationToken).ConfigureAwait(false);
            return outcome switch
            {
                AppJobCancelled cancelled => await audit.RecordedAsync(
                    HttpContext,
                    Results.Json(new CancelAppJobResponse(cancelled.Id, AppJobStates.Cancelled, cancelled.AlreadyCancelled), HostingJson.Options),
                    key.ProjectId,
                    AppManagementAuditActions.AppJobCancelled,
                    AuditTargets.App,
                    key.Name,
                    AuditStore.Details(
                        ("job_id", cancelled.Id),
                        ("already_cancelled", cancelled.AlreadyCancelled ? "true" : "false"))).ConfigureAwait(false),
                AppJobNotFound => AppManagementSupport.NotFound("job_not_found", "The job was not found."),
                AppJobNotCancellable notCancellable => AppManagementSupport.Conflict("job_not_cancellable", $"A job in state '{notCancellable.State}' cannot be cancelled."),
                HostFailure failure => AppEndpointSupport.Error(AppManagementSupport.MapHostFailure(failure)),
            };
        }, cancellationToken);
    }
}
