using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.OpenApi;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Hosting.Queues;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Management;

internal static class AppDeadLetterSupport
{
    internal const int MaxPayloadBytes = 4096;
    internal const int MaxBatchIds = 100;

    internal static async ValueTask<(DatabaseInfo? Db, IResult? Error)> ResolveQueueDbAsync(
        SystemStore system,
        ServerConfig config,
        AppKey key,
        AppReleaseAppRecord record,
        ResolveAppLimits resolveLimits,
        string queueName,
        CancellationToken cancellationToken)
    {
        if (!AppQueueFormat.IsValidQueueName(queueName))
        {
            return (null, AppManagementSupport.BadRequest("Queue name is invalid."));
        }

        var manifestResult = await AppManagementSupport.LoadActiveManifestAsync(record, resolveLimits, cancellationToken).ConfigureAwait(false);
        if (manifestResult is not AppManifest manifest)
        {
            return (null, AppEndpointSupport.Error(manifestResult switch
            {
                HostingError error => error,
                AppManifest => HostingError.Failed(),
            }));
        }

        var binding = manifest.Queues.FirstOrDefault(q => string.Equals(q.Name, queueName, StringComparison.Ordinal));
        if (binding is null)
        {
            return (null, AppManagementSupport.NotFound("queue_not_found", $"Queue '{queueName}' is not declared in the active release manifest."));
        }

        var db = await AppManagementSupport.ResolveBoundDatabaseAsync(system, config, key, manifest, binding.Database, cancellationToken).ConfigureAwait(false);
        if (db is null)
        {
            return (null, RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "database_unavailable", "The queue database is unavailable in this region."));
        }

        return (db, null);
    }

    internal static (string Text, bool Truncated) TruncateUtf8(string raw, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(raw) <= maxBytes)
        {
            return (raw, false);
        }

        var bytes = 0;
        var length = 0;
        foreach (var rune in raw.EnumerateRunes())
        {
            var runeBytes = rune.Utf8SequenceLength;
            if (bytes + runeBytes > maxBytes)
            {
                break;
            }

            bytes += runeBytes;
            length += rune.Utf16SequenceLength;
        }

        return (raw[..length], true);
    }

    internal static bool ValidateBatchIds(AppDeadMessageBatchRequest? request, out string[] ids, out IResult? error)
    {
        if (request?.Ids is not { Count: >= 1 and <= MaxBatchIds })
        {
            ids = [];
            error = AppManagementSupport.BadRequest($"ids must contain between 1 and {MaxBatchIds} message IDs.");
            return false;
        }

        var seen = new HashSet<string>(request.Ids.Count, StringComparer.Ordinal);
        var list = new List<string>(request.Ids.Count);
        for (var i = 0; i < request.Ids.Count; i++)
        {
            var id = request.Ids[i];
            if (!Identifiers.IsValidDocumentId(id))
            {
                ids = [];
                error = AppManagementSupport.BadRequest("All message IDs must be valid document identifiers.");
                return false;
            }

            if (seen.Add(id))
            {
                list.Add(id);
            }
        }

        ids = list.ToArray();
        error = null;
        return true;
    }
}

public sealed class ListAppDeadMessagesEndpoint(
    RequestAuth auth,
    DocumentEngine? engine = null,
    SystemStore? system = null,
    ServerConfig? config = null,
    AppReleaseStore? releases = null,
    ResolveAppLimits? resolveLimits = null)
    : EndpointWithoutRequest<IResult>
{
    private const int DefaultLimit = 50;
    private const int MaxLimit = 200;

    public override void Configure()
    {
        Get("/projects/{projectId}/apps/{app}/queues/{queue}/dead");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("List dead-letter queue messages");
        Description("Lists failed (dead-lettered) messages for a manifest queue with cursor pagination. Pass payload=1 to include untrusted payload JSON truncated to 4 KiB (requires Admin, or apps:invoke for API keys). Metadata requires Viewer, or apps:read for API keys.");
        QueryParameter("limit", "Optional page size (1-200, default 50).", JsonSchemaType.Integer);
        QueryParameter("cursor", CursorPagination.CursorDescription, JsonSchemaType.String);
        QueryParameter("payload", "Optional flag (1) to include untrusted payloads truncated to 4 KiB. Requires admin scope.", JsonSchemaType.String);
        Produces<AppDeadMessageListResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (releases is null || resolveLimits is null || engine is null || system is null || config is null)
        {
            return ValueTask.FromResult(AppEndpointSupport.Disabled());
        }

        return AppManagementSupport.WithAppAsync(HttpContext, auth, releases, async (key, record) =>
        {
            var queueName = DatabaseAccess.RouteValue(HttpContext, "queue");
            var rawPayload = HttpContext.Request.Query["payload"].ToString();
            var includePayload = string.Equals(rawPayload, "1", StringComparison.Ordinal)
                || string.Equals(rawPayload, "true", StringComparison.OrdinalIgnoreCase);

            if (includePayload && !await HasPayloadScopeAsync(key.ProjectId, cancellationToken).ConfigureAwait(false))
            {
                return RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "forbidden", "Reading dead-letter payloads requires admin access (apps:invoke scope for API keys).");
            }

            var limit = DefaultLimit;
            var rawLimit = HttpContext.Request.Query["limit"];
            if (rawLimit.Count > 1 || (rawLimit.Count == 1
                && (!int.TryParse(rawLimit[0], NumberStyles.None, CultureInfo.InvariantCulture, out limit)
                    || limit is < 1 or > MaxLimit)))
            {
                return AppManagementSupport.BadRequest($"limit must be an integer between 1 and {MaxLimit}.");
            }

            var (db, error) = await AppDeadLetterSupport.ResolveQueueDbAsync(system, config, key, record, resolveLimits, queueName, cancellationToken).ConfigureAwait(false);
            if (error is not null)
            {
                return error;
            }

            var rawCursor = HttpContext.Request.Query["cursor"].ToString();
            var cursor = string.IsNullOrEmpty(rawCursor) ? null : rawCursor;
            var where = new FilterNode(
                FilterOperator.And,
                Children:
                [
                    new FilterNode(FilterOperator.Eq, AppQueueFormat.Queue, JsonSerializer.SerializeToElement(queueName, HostingJson.Options)),
                    new FilterNode(FilterOperator.Eq, AppQueueFormat.State, JsonSerializer.SerializeToElement(AppQueueFormat.Dead, HostingJson.Options)),
                ]);
            var query = new QueryRequest(
                Where: where,
                Sort: [new SortSpec("id", SortDirection.Desc)],
                Limit: limit,
                Cursor: cursor,
                IncludeTotal: false);

            var dbKey = SystemStore.ProjectDbKey(key.ProjectId, db!.Name);
            var result = await engine.QueryAsync(dbKey, AppQueueFormat.Collection, query, cancellationToken).ConfigureAwait(false);
            return result switch
            {
                QueryResponse page => Results.Json(
                    new AppDeadMessageListResponse(queueName, MapItems(page.Items, includePayload), page.NextCursor),
                    HostingJson.Options),
                CollectionNotFound => Results.Json(new AppDeadMessageListResponse(queueName, [], null), HostingJson.Options),
                EngineValidationFailure => AppManagementSupport.BadRequest("Invalid dead-letter query or cursor."),
                StorageFailure => AppEndpointSupport.Error(HostingError.Storage()),
            };
        }, cancellationToken);
    }

    private async ValueTask<bool> HasPayloadScopeAsync(string projectId, CancellationToken cancellationToken)
    {
        var caller = await auth.ResolveCallerAsync(HttpContext, cancellationToken).ConfigureAwait(false);
        return caller switch
        {
            AuthenticatedApiKey apiKey => apiKey.ProjectId == projectId
                && ((apiKey.Scopes & ApiKeyScopes.Admin) == ApiKeyScopes.Admin
                    || (apiKey.Scopes & ApiKeyScopes.AppsInvoke) == ApiKeyScopes.AppsInvoke),
            AuthenticatedUser => await auth.AuthorizeUserRoleAsync(HttpContext, projectId, cancellationToken).ConfigureAwait(false) switch
            {
                ProjectRoleGranted granted => granted.Role >= ProjectRole.Admin,
                AccessDenied => false,
            },
            UnauthorizedCaller => false,
        };
    }

    private static AppDeadMessageItem[] MapItems(IReadOnlyList<StoredDocument> docs, bool includePayload)
    {
        var items = new List<AppDeadMessageItem>(docs.Count);
        for (var i = 0; i < docs.Count; i++)
        {
            if (!AppQueueRecord.TryRead(docs[i], out var msg))
            {
                continue;
            }

            var rawPayload = msg.Payload.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                ? string.Empty
                : msg.Payload.GetRawText();
            var sizeBytes = rawPayload.Length == 0 ? 0 : Encoding.UTF8.GetByteCount(rawPayload);
            var failedAt = msg.FinishedAtMs is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : (DateTimeOffset?)null;
            var tenantId = string.IsNullOrEmpty(msg.Tenant) ? null : msg.Tenant;

            if (includePayload)
            {
                var (text, truncated) = AppDeadLetterSupport.TruncateUtf8(rawPayload, AppDeadLetterSupport.MaxPayloadBytes);
                items.Add(new AppDeadMessageItem(
                    msg.Id,
                    msg.Attempts,
                    msg.MaxAttempts,
                    failedAt,
                    msg.DeadReason,
                    msg.LastError,
                    tenantId,
                    sizeBytes,
                    Payload: text,
                    PayloadTruncated: truncated,
                    PayloadUntrusted: true));
            }
            else
            {
                items.Add(new AppDeadMessageItem(
                    msg.Id,
                    msg.Attempts,
                    msg.MaxAttempts,
                    failedAt,
                    msg.DeadReason,
                    msg.LastError,
                    tenantId,
                    sizeBytes));
            }
        }

        return items.ToArray();
    }
}

public sealed class RetryAppDeadMessagesEndpoint(
    RequestAuth auth,
    AuditStore audit,
    DocumentEngine? engine = null,
    SystemStore? system = null,
    ServerConfig? config = null,
    AppReleaseStore? releases = null,
    ResolveAppLimits? resolveLimits = null,
    TimeProvider? time = null)
    : Endpoint<AppDeadMessageBatchRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/apps/{app}/queues/{queue}/dead/retry");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Retry dead-letter queue messages");
        Description("Moves one or more dead-lettered messages back to ready state with attempts reset to 0. Non-dead or missing IDs are reported in skipped. Requires Admin, or apps:invoke for API keys.");
        Produces<RetryAppDeadMessagesResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(AppDeadMessageBatchRequest request, CancellationToken cancellationToken)
    {
        if (releases is null || resolveLimits is null || engine is null || system is null || config is null || time is null)
        {
            return ValueTask.FromResult(AppEndpointSupport.Disabled());
        }

        return AppManagementSupport.WithAppAsync(HttpContext, auth, releases, async (key, record) =>
        {
            if (!AppDeadLetterSupport.ValidateBatchIds(request, out var ids, out var idError))
            {
                return idError!;
            }

            var queueName = DatabaseAccess.RouteValue(HttpContext, "queue");
            var (db, dbError) = await AppDeadLetterSupport.ResolveQueueDbAsync(system, config, key, record, resolveLimits, queueName, cancellationToken).ConfigureAwait(false);
            if (dbError is not null)
            {
                return dbError;
            }

            var dbKey = SystemStore.ProjectDbKey(key.ProjectId, db!.Name);
            var nowMs = time.GetUtcNow().ToUnixTimeMilliseconds();
            var retried = new List<string>(ids.Length);
            var skipped = new List<AppDeadMessageSkipped>();
            var patch = JsonSerializer.SerializeToElement(new JsonObject
            {
                [AppQueueFormat.State] = AppQueueFormat.Ready,
                [AppQueueFormat.Attempts] = 0,
                [AppQueueFormat.VisibleAt] = nowMs,
                [AppQueueFormat.UnsetKey] = new JsonArray(
                    AppQueueFormat.LeaseOwner,
                    AppQueueFormat.LeaseId,
                    AppQueueFormat.DeadReason,
                    AppQueueFormat.FinishedAt),
            });

            for (var i = 0; i < ids.Length; i++)
            {
                var id = ids[i];
                var existing = await engine.GetDocumentAsync(dbKey, AppQueueFormat.Collection, id, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (existing is not StoredDocument doc)
                {
                    skipped.Add(new AppDeadMessageSkipped(id, "not_found"));
                    continue;
                }

                if (!AppQueueRecord.TryRead(doc, out var msg) || !string.Equals(msg.Queue, queueName, StringComparison.Ordinal))
                {
                    skipped.Add(new AppDeadMessageSkipped(id, "not_found"));
                    continue;
                }

                if (!string.Equals(msg.State, AppQueueFormat.Dead, StringComparison.Ordinal))
                {
                    skipped.Add(new AppDeadMessageSkipped(id, "not_dead"));
                    continue;
                }

                var updated = await engine.UpdateDocumentConditionalAsync(
                    dbKey,
                    AppQueueFormat.Collection,
                    id,
                    patch,
                    partial: true,
                    doc.UpdatedAt.ToString("O", CultureInfo.InvariantCulture),
                    cancellationToken).ConfigureAwait(false);

                if (updated is StoredDocument)
                {
                    retried.Add(id);
                }
                else
                {
                    skipped.Add(new AppDeadMessageSkipped(id, "conflict"));
                }
            }

            var response = new RetryAppDeadMessagesResponse(queueName, retried, skipped);
            return await audit.RecordedAsync(
                HttpContext,
                Results.Json(response, HostingJson.Options),
                key.ProjectId,
                AppManagementAuditActions.AppQueueDeadRetried,
                AuditTargets.App,
                key.Name,
                AuditStore.Details(
                    ("queue", queueName),
                    ("retried_count", retried.Count.ToString(CultureInfo.InvariantCulture)))).ConfigureAwait(false);
        }, cancellationToken);
    }
}

public sealed class DeleteAppDeadMessagesEndpoint(
    RequestAuth auth,
    AuditStore audit,
    DocumentEngine? engine = null,
    SystemStore? system = null,
    ServerConfig? config = null,
    AppReleaseStore? releases = null,
    ResolveAppLimits? resolveLimits = null)
    : Endpoint<AppDeadMessageBatchRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/apps/{app}/queues/{queue}/dead/delete");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Delete dead-letter queue messages");
        Description("Permanently removes one or more dead-lettered messages from the queue's bound project database. Non-dead or missing IDs are reported in skipped. Requires Admin, or apps:invoke for API keys.");
        Produces<DeleteAppDeadMessagesResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(AppDeadMessageBatchRequest request, CancellationToken cancellationToken)
    {
        if (releases is null || resolveLimits is null || engine is null || system is null || config is null)
        {
            return ValueTask.FromResult(AppEndpointSupport.Disabled());
        }

        return AppManagementSupport.WithAppAsync(HttpContext, auth, releases, async (key, record) =>
        {
            if (!AppDeadLetterSupport.ValidateBatchIds(request, out var ids, out var idError))
            {
                return idError!;
            }

            var queueName = DatabaseAccess.RouteValue(HttpContext, "queue");
            var (db, dbError) = await AppDeadLetterSupport.ResolveQueueDbAsync(system, config, key, record, resolveLimits, queueName, cancellationToken).ConfigureAwait(false);
            if (dbError is not null)
            {
                return dbError;
            }

            var dbKey = SystemStore.ProjectDbKey(key.ProjectId, db!.Name);
            var deleted = new List<string>(ids.Length);
            var skipped = new List<AppDeadMessageSkipped>();

            for (var i = 0; i < ids.Length; i++)
            {
                var id = ids[i];
                var existing = await engine.GetDocumentAsync(dbKey, AppQueueFormat.Collection, id, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (existing is not StoredDocument doc)
                {
                    skipped.Add(new AppDeadMessageSkipped(id, "not_found"));
                    continue;
                }

                if (!AppQueueRecord.TryRead(doc, out var msg) || !string.Equals(msg.Queue, queueName, StringComparison.Ordinal))
                {
                    skipped.Add(new AppDeadMessageSkipped(id, "not_found"));
                    continue;
                }

                if (!string.Equals(msg.State, AppQueueFormat.Dead, StringComparison.Ordinal))
                {
                    skipped.Add(new AppDeadMessageSkipped(id, "not_dead"));
                    continue;
                }

                var removed = await engine.DeleteDocumentConditionalAsync(
                    dbKey,
                    AppQueueFormat.Collection,
                    id,
                    doc.UpdatedAt.ToString("O", CultureInfo.InvariantCulture),
                    cancellationToken).ConfigureAwait(false);

                if (removed is DocumentDeleted)
                {
                    deleted.Add(id);
                }
                else
                {
                    skipped.Add(new AppDeadMessageSkipped(id, "conflict"));
                }
            }

            var response = new DeleteAppDeadMessagesResponse(queueName, deleted, skipped);
            return await audit.RecordedAsync(
                HttpContext,
                Results.Json(response, HostingJson.Options),
                key.ProjectId,
                AppManagementAuditActions.AppQueueDeadDeleted,
                AuditTargets.App,
                key.Name,
                AuditStore.Details(
                    ("queue", queueName),
                    ("deleted_count", deleted.Count.ToString(CultureInfo.InvariantCulture)))).ConfigureAwait(false);
        }, cancellationToken);
    }
}
