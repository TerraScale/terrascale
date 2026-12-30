using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Features.Webhooks;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Transfers;

public static class InheritedKinds
{
    public const string ApiKey = "api_key";
    public const string OAuthClient = "oauth_client";
    public const string Webhook = "webhook";
    public const string Member = "member";
    public const string Invite = "invite";
    public const string SignInClient = "app_auth_client";
    public const string CustomDomain = "custom_domain";
}

public static class InheritedDecisions
{
    public const string Keep = "keep";
    public const string Revoke = "revoke";
    public const string RevokeLater = "revoke_later";
}

public sealed record InheritedItem(
    string Kind,
    string Id,
    string Name,
    string? Detail,
    DateTimeOffset? CreatedAt,
    bool FromPreviousOwner,
    string? Decision,
    DateTimeOffset? RevokeAt);

public sealed record InheritedAccessResponse(string TransferId, string ProjectId, string PreviousOwner, DateTimeOffset? SwitchedAt, IReadOnlyList<InheritedItem> Items, bool AllReviewed);

public sealed record ReviewInheritedRequest(string? Kind, string? Id, string? Decision, DateTimeOffset? RevokeAt = null);

public readonly union InheritedAccessOutcome(InheritedAccessResponse, TransferNotFound, SystemStorageError);

public sealed partial class InheritedAccess(
    DocumentEngine engine,
    TransferStore store,
    SystemStore systemStore,
    ProjectTeamStore team,
    AuthStore authStore,
    WebhookService webhooks,
    TransferFit fit,
    TransferAudit audit,
    AuditStore log,
    TimeProvider time)
{
    public const string RevokedReason = "inherited_access_review";

    public const string ScheduledReason = "inherited_access_schedule";

    public static readonly TimeSpan MaxRevokeDelay = TimeSpan.FromDays(30);

    private readonly SemaphoreSlim[] _gates = [.. Enumerable.Range(0, 32).Select(static _ => new SemaphoreSlim(1, 1))];

    private sealed record Review(string Decision, DateTimeOffset? RevokeAt);

    public async ValueTask<InheritedAccessOutcome> ListAsync(string transferId, string userId, CancellationToken cancellationToken)
    {
        if (await OwnedAsync(transferId, userId, cancellationToken) is not ProjectTransfer transfer)
        {
            return await OwnedAsync(transferId, userId, cancellationToken) switch
            {
                SystemStorageError s => s,
                TransferNotFound or ProjectTransfer => new TransferNotFound("Transfer not found."),
            };
        }

        var reviews = await ReviewsAsync(transfer.Id, cancellationToken);
        var project = await systemStore.GetProjectAsync(transfer.ProjectId, cancellationToken);
        if (project is not ProjectInfo found)
        {
            return new TransferNotFound("Transfer not found.");
        }

        var switched = transfer.SwitchedAt ?? time.GetUtcNow();
        var items = new List<InheritedItem>();
        var senderKeys = await systemStore.ListApiKeysCreatedByAsync(found.Id, transfer.FromUserId, cancellationToken) is IReadOnlyList<ApiKeyInfo> mine
            ? mine.Select(static key => key.Id).ToHashSet(StringComparer.Ordinal)
            : [];
        switch (await systemStore.ListApiKeysAsync(found.Id, cancellationToken))
        {
            case IReadOnlyList<ApiKeyInfo> keys:
                items.AddRange(keys.Where(key => key.CreatedAt <= switched).Select(key => Item(reviews, InheritedKinds.ApiKey, key.Id, key.Name, key.Prefix + "…", key.CreatedAt, senderKeys.Contains(key.Id))));
                break;
            case SystemStorageError s:
                return s;
        }

        switch (await authStore.ListOAuthClientsAsync(found.Id, new PageRequest(CursorPagination.MaxLimit, 0), cancellationToken))
        {
            case ItemPage<OAuthClientInfo> clients:
                items.AddRange(clients.Items.Where(client => client.CreatedAt <= switched).Select(client => Item(reviews, InheritedKinds.OAuthClient, client.Id, client.Name, string.Join(", ", client.RedirectUris), client.CreatedAt, true)));
                break;
            case SystemStorageError s:
                return s;
        }

        switch (await webhooks.ListAsync(found.Id, cancellationToken))
        {
            case WebhookListResponse hooks:
                items.AddRange(hooks.Webhooks.Where(hook => hook.CreatedAt <= switched).Select(hook => Item(reviews, InheritedKinds.Webhook, hook.Id, hook.Description ?? hook.Url, hook.Url, hook.CreatedAt, true)));
                break;
            case WebhookStorageFailure failure:
                return new SystemStorageError(failure.Message);
        }

        if (await fit.SignInClientItemsAsync(found.Id, cancellationToken) is not { } signInClients
            || await fit.CustomDomainItemsAsync(found.Id, cancellationToken) is not { } domainItems)
        {
            return new SystemStorageError("Could not read the project's sign-in clients and domains.");
        }

        items.AddRange(signInClients.Where(client => client.CreatedAt <= switched).Select(client => Item(reviews, InheritedKinds.SignInClient, client.Id, client.Name, client.Detail, client.CreatedAt, true)));
        items.AddRange(domainItems.Where(domain => domain.CreatedAt <= switched).Select(domain => Item(reviews, InheritedKinds.CustomDomain, domain.Id, domain.Name, domain.Detail, domain.CreatedAt, true)));

        switch (await team.ListMembersAsync(found, cancellationToken))
        {
            case IReadOnlyList<ProjectMemberInfo> members:
                items.AddRange(members
                    .Where(member => member.UserId != userId && member.JoinedAt <= switched)
                    .Select(member => Item(reviews, InheritedKinds.Member, member.UserId, member.Name.Length > 0 ? member.Name : member.Email, $"{member.Email} · {member.Role}", member.JoinedAt, member.UserId == transfer.FromUserId)));
                break;
            case SystemStorageError s:
                return s;
        }

        var senderEmail = await authStore.GetUserByIdAsync(transfer.FromUserId, cancellationToken) is UserInfo sender ? sender.Email : null;
        switch (await team.ListPendingInvitesAsync(found.Id, cancellationToken))
        {
            case IReadOnlyList<ProjectInviteInfo> invites:
                items.AddRange(invites.Select(invite => Item(reviews, InheritedKinds.Invite, invite.Id, invite.Email, invite.Role, invite.CreatedAt,
                    senderEmail is { } email && string.Equals(invite.InvitedBy, email, StringComparison.OrdinalIgnoreCase))));
                break;
            case SystemStorageError s:
                return s;
        }

        return new InheritedAccessResponse(transfer.Id, found.Id, transfer.FromName, transfer.SwitchedAt, items, items.All(static item => item.Decision is not null));
    }

    public async ValueTask<IResult> ReviewAsync(HttpContext context, string transferId, AuthenticatedUser user, ReviewInheritedRequest request, CancellationToken cancellationToken)
    {
        if (request.Kind is not { Length: > 0 } kind || request.Id is not { Length: > 0 } id || request.Decision is not { Length: > 0 } decision)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "kind, id and decision are required.");
        }

        if (decision is not (InheritedDecisions.Keep or InheritedDecisions.Revoke or InheritedDecisions.RevokeLater))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "decision must be keep, revoke or revoke_later.");
        }

        if (decision != InheritedDecisions.Keep && kind != InheritedKinds.ApiKey)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "Only keys can be revoked here. Remove other items on their own page, then mark them as reviewed.");
        }

        var now = time.GetUtcNow();
        if (decision == InheritedDecisions.RevokeLater && (request.RevokeAt is not { } later || later <= now || later > now + MaxRevokeDelay))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "revokeAt must be in the next 30 days.");
        }

        var listed = await ListAsync(transferId, user.UserId, cancellationToken);
        if (listed is not InheritedAccessResponse response)
        {
            return listed switch
            {
                TransferNotFound => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "transfer_not_found", "Transfer not found."),
                SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
                InheritedAccessResponse => RequestAuth.StorageErrorResult("Could not read the inherited access."),
            };
        }

        if (!response.Items.Any(item => item.Kind == kind && item.Id == id))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "item_not_found", "This item is not part of the inherited access.");
        }

        var gate = _gates[(uint)string.GetHashCode(id, StringComparison.Ordinal) % (uint)_gates.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (await ApplyAsync(context, response, user.UserId, kind, id, decision, request.RevokeAt, cancellationToken) is { } failure)
            {
                return RequestAuth.StorageErrorResult(failure.Message);
            }
        }
        finally
        {
            gate.Release();
        }

        if (await ListAsync(transferId, user.UserId, cancellationToken) is InheritedAccessResponse { AllReviewed: true } done && !response.AllReviewed)
        {
            await audit.InheritedAccessReviewedAsync(done.ProjectId, done.TransferId, user.UserId, user.Email, cancellationToken);
        }

        return await ListAsync(transferId, user.UserId, cancellationToken) switch
        {
            InheritedAccessResponse updated => Results.Json(updated, ServerJson.Options),
            TransferNotFound => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "transfer_not_found", "Transfer not found."),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }

    private async ValueTask<SystemStorageError?> ApplyAsync(
        HttpContext context,
        InheritedAccessResponse response,
        string userId,
        string kind,
        string id,
        string decision,
        DateTimeOffset? revokeAt,
        CancellationToken cancellationToken)
    {
        if (decision == InheritedDecisions.Revoke)
        {
            switch (await systemStore.RevokeApiKeyAsync(response.ProjectId, id, cancellationToken))
            {
                case ApiKeyRevoked revoked:
                    await log.RecordAsync(context, response.ProjectId, AuditActions.ApiKeyRevoked, AuditTargets.ApiKey, id, AuditStore.Details(
                        ("name", revoked.Name), ("prefix", revoked.Prefix), ("reason", RevokedReason), ("transfer", response.TransferId)));
                    break;
                case SystemNotFound:
                    break;
                case SystemStorageError s:
                    return s;
            }
        }

        if (decision == InheritedDecisions.RevokeLater
            && await ScheduleRevokeAsync(response.ProjectId, id, response.TransferId, userId, revokeAt!.Value, cancellationToken) is { } scheduleFailure)
        {
            return scheduleFailure;
        }

        if (await SaveReviewAsync(response, kind, id, decision, revokeAt, userId, cancellationToken) is { } failure)
        {
            return failure;
        }

        if (kind == InheritedKinds.ApiKey && decision != InheritedDecisions.RevokeLater)
        {
            _ = await engine.DeleteDocumentAsync(SystemStore.SystemDb, KeyRevokeSchedule.Collection, KeyRevokeSchedule.IdOf(id), cancellationToken);
        }

        return null;
    }

    private async ValueTask<TransferLookupOutcome> OwnedAsync(string transferId, string userId, CancellationToken cancellationToken)
    {
        var found = await store.GetAsync(transferId, cancellationToken);
        if (found is not ProjectTransfer { State: TransferStates.Completed } transfer || transfer.ToUserId != userId)
        {
            return found switch
            {
                SystemStorageError s => s,
                TransferNotFound or ProjectTransfer => new TransferNotFound("Transfer not found."),
            };
        }

        return await systemStore.GetProjectAsync(transfer.ProjectId, cancellationToken) switch
        {
            ProjectInfo project when project.OwnerId == userId => transfer,
            ProjectInfo or SystemNotFound => new TransferNotFound("Transfer not found."),
            SystemStorageError s => s,
        };
    }

    private static InheritedItem Item(IReadOnlyDictionary<string, Review> reviews, string kind, string id, string name, string? detail, DateTimeOffset? createdAt, bool fromPrevious) =>
        reviews.TryGetValue(kind + ":" + id, out var review)
            ? new InheritedItem(kind, id, name, detail, createdAt, fromPrevious, review.Decision, review.RevokeAt)
            : new InheritedItem(kind, id, name, detail, createdAt, fromPrevious, null, null);

    private async ValueTask<IReadOnlyDictionary<string, Review>> ReviewsAsync(string transferId, CancellationToken cancellationToken)
    {
        var found = await engine.QueryAsync(
            SystemStore.SystemDb,
            TransferStore.ReviewsCollection,
            new QueryRequest(Where: new FilterNode(FilterOperator.Eq, "transfer_id", SystemDocuments.ToElement(transferId)), Limit: 1000, IncludeTotal: false),
            cancellationToken);
        var reviews = new Dictionary<string, Review>(StringComparer.Ordinal);
        if (found is QueryResponse response)
        {
            foreach (var doc in response.Items)
            {
                var key = SystemDocuments.ReadString(doc, "item_kind") + ":" + SystemDocuments.ReadString(doc, "item_id");
                var revokeAt = SystemDocuments.ReadString(doc, "revoke_at") is { } at && DateTimeOffset.TryParse(at, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : (DateTimeOffset?)null;
                reviews[key] = new Review(SystemDocuments.ReadString(doc, "decision") ?? InheritedDecisions.Keep, revokeAt);
            }
        }

        return reviews;
    }

    private async ValueTask<SystemStorageError?> SaveReviewAsync(InheritedAccessResponse response, string kind, string id, string decision, DateTimeOffset? revokeAt, string userId, CancellationToken cancellationToken)
    {
        var docId = "iar_" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{response.TransferId}:{kind}:{id}")))[..40];
        var saved = await engine.UpsertDocumentAsync(SystemStore.SystemDb, TransferStore.ReviewsCollection, docId, SystemDocuments.BuildJson(new Dictionary<string, object?>
        {
            ["project_id"] = response.ProjectId,
            ["transfer_id"] = response.TransferId,
            ["item_kind"] = kind,
            ["item_id"] = id,
            ["decision"] = decision,
            ["revoke_at"] = revokeAt is { } at ? SystemDocuments.Timestamp(at) : null,
            ["reviewed_by"] = userId,
            ["reviewed_at"] = SystemDocuments.Timestamp(time.GetUtcNow()),
        }), cancellationToken);
        return Failure(saved);
    }

    private async ValueTask<SystemStorageError?> ScheduleRevokeAsync(string projectId, string keyId, string transferId, string userId, DateTimeOffset revokeAt, CancellationToken cancellationToken)
    {
        var saved = await engine.UpsertDocumentAsync(SystemStore.SystemDb, KeyRevokeSchedule.Collection, KeyRevokeSchedule.IdOf(keyId), SystemDocuments.BuildJson(new Dictionary<string, object?>
        {
            ["project_id"] = projectId,
            ["key_id"] = keyId,
            ["transfer_id"] = transferId,
            ["scheduled_by"] = userId,
            ["revoke_at"] = SystemDocuments.Timestamp(revokeAt),
            ["created_at"] = SystemDocuments.Timestamp(time.GetUtcNow()),
        }), cancellationToken);
        return Failure(saved);
    }

    private static SystemStorageError? Failure(WriteDocumentOutcome outcome) => outcome switch
    {
        StoredDocument => null,
        CollectionNotFound nf => new SystemStorageError(nf.Name),
        DocumentNotFound dnf => new SystemStorageError(dnf.Id),
        EngineValidationFailure v => new SystemStorageError(v.Message),
        UniqueConstraintFailure u => new SystemStorageError(u.Detail),
        ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
        StorageFailure s => new SystemStorageError(s.Detail),
    };
}

public sealed partial class KeyRevokeWorker(DocumentEngine engine, SystemStore systemStore, AuditStore audit, ProjectAuthority authority, TimeProvider time, ILogger<KeyRevokeWorker> logger) : BackgroundService
{
    private enum DueStep
    {
        Wait,
        Drop,
        End,
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), time, stoppingToken);
                if (authority.IsLocalAuthority)
                {
                    await RunAsync(stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public async ValueTask RunAsync(CancellationToken cancellationToken)
    {
        var due = new FilterNode(FilterOperator.Lte, "revoke_at", SystemDocuments.ToElement(SystemDocuments.Timestamp(time.GetUtcNow())));
        foreach (var schedule in await FindAsync(KeyRevokeSchedule.Collection, due, cancellationToken))
        {
            if (SystemDocuments.ReadString(schedule, "project_id") is not { } projectId || SystemDocuments.ReadString(schedule, "key_id") is not { } keyId)
            {
                continue;
            }

            switch (Step(schedule, await NewestAsync(projectId, keyId, cancellationToken)))
            {
                case DueStep.Wait:
                    break;
                case DueStep.Drop:
                    await DropAsync(schedule, cancellationToken);
                    LogKept(logger, keyId, projectId);
                    break;
                case DueStep.End:
                    if (await EndAsync(projectId, keyId, SystemDocuments.ReadString(schedule, "transfer_id"), SystemDocuments.ReadString(schedule, "scheduled_by"), cancellationToken))
                    {
                        await DropAsync(schedule, cancellationToken);
                    }

                    break;
            }
        }

        var decided = new FilterNode(FilterOperator.And, Children:
        [
            new FilterNode(FilterOperator.Eq, "item_kind", SystemDocuments.ToElement(InheritedKinds.ApiKey)),
            new FilterNode(FilterOperator.Eq, "decision", SystemDocuments.ToElement(InheritedDecisions.RevokeLater)),
            due,
        ]);
        foreach (var review in await FindAsync(TransferStore.ReviewsCollection, decided, cancellationToken))
        {
            if (SystemDocuments.ReadString(review, "project_id") is not { } projectId
                || SystemDocuments.ReadString(review, "item_id") is not { } keyId
                || await NewestAsync(projectId, keyId, cancellationToken) is not { } newest)
            {
                continue;
            }

            var superseded = !string.Equals(newest.Id, review.Id, StringComparison.Ordinal);
            if (superseded
                || newest.UpdatedAt == review.UpdatedAt
                && await EndAsync(projectId, keyId, SystemDocuments.ReadString(review, "transfer_id"), SystemDocuments.ReadString(review, "reviewed_by"), cancellationToken))
            {
                await SettleAsync(review, cancellationToken);
            }
        }
    }

    private async ValueTask<IReadOnlyList<StoredDocument>> FindAsync(string collection, FilterNode where, CancellationToken cancellationToken) =>
        await engine.QueryAsync(SystemStore.SystemDb, collection, new QueryRequest(Where: where, Limit: 100, IncludeTotal: false), cancellationToken) is QueryResponse response
            ? response.Items
            : [];

    private async ValueTask<bool> EndAsync(string projectId, string keyId, string? transferId, string? decidedBy, CancellationToken cancellationToken)
    {
        switch (await systemStore.RevokeApiKeyAsync(projectId, keyId, cancellationToken))
        {
            case ApiKeyRevoked revoked:
                await audit.RecordAsync(new DefaultHttpContext(), projectId, AuditActions.ApiKeyRevoked, AuditTargets.ApiKey, keyId, AuditStore.Details(
                    ("name", revoked.Name),
                    ("prefix", revoked.Prefix),
                    ("reason", InheritedAccess.ScheduledReason),
                    ("transfer", transferId),
                    ("scheduledBy", decidedBy)));
                LogRevoked(logger, keyId, projectId);
                return true;
            case SystemNotFound:
                return true;
            case SystemStorageError s:
                LogFailed(logger, keyId, s.Message);
                break;
        }

        return false;
    }

    private async ValueTask SettleAsync(StoredDocument review, CancellationToken cancellationToken) =>
        _ = await engine.UpdateDocumentConditionalAsync(
            SystemStore.SystemDb,
            TransferStore.ReviewsCollection,
            review.Id,
            SystemDocuments.BuildJson(new Dictionary<string, object?> { ["revoke_at"] = null }),
            partial: true,
            expectedUpdatedAt: SystemDocuments.Timestamp(review.UpdatedAt),
            cancellationToken: cancellationToken);

    private async ValueTask DropAsync(StoredDocument schedule, CancellationToken cancellationToken) =>
        _ = await engine.DeleteDocumentConditionalAsync(
            SystemStore.SystemDb, KeyRevokeSchedule.Collection, schedule.Id, SystemDocuments.Timestamp(schedule.UpdatedAt), cancellationToken);

    private async ValueTask<StoredDocument?> NewestAsync(string projectId, string keyId, CancellationToken cancellationToken)
    {
        var found = await engine.QueryAsync(
            SystemStore.SystemDb,
            TransferStore.ReviewsCollection,
            new QueryRequest(
                Where: new FilterNode(FilterOperator.And, Children:
                [
                    new FilterNode(FilterOperator.Eq, "project_id", SystemDocuments.ToElement(projectId)),
                    new FilterNode(FilterOperator.Eq, "item_kind", SystemDocuments.ToElement(InheritedKinds.ApiKey)),
                    new FilterNode(FilterOperator.Eq, "item_id", SystemDocuments.ToElement(keyId)),
                ]),
                Sort: [new SortSpec("reviewed_at", SortDirection.Desc)],
                Limit: 1,
                IncludeTotal: false),
            cancellationToken);
        return found is QueryResponse { Items: [var newest, ..] } ? newest : null;
    }

    private DueStep Step(StoredDocument schedule, StoredDocument? newest)
    {
        if (newest is null)
        {
            return DueStep.Wait;
        }

        if (SystemDocuments.ReadString(newest, "decision") == InheritedDecisions.RevokeLater)
        {
            return SystemDocuments.ReadTimestamp(newest, "revoke_at") is { } at && at > time.GetUtcNow() ? DueStep.Wait : DueStep.End;
        }

        return SystemDocuments.ReadTimestamp(newest, "reviewed_at") >= SystemDocuments.ReadTimestamp(schedule, "created_at") ? DueStep.Drop : DueStep.Wait;
    }

    [LoggerMessage(EventId = 8391, Level = LogLevel.Information, Message = "Revoked inherited key {KeyId} of project {ProjectId} as scheduled")]
    private static partial void LogRevoked(ILogger logger, string keyId, string projectId);

    [LoggerMessage(EventId = 8393, Level = LogLevel.Information, Message = "Dropped the scheduled revoke of key {KeyId} of project {ProjectId}: its owner decided otherwise afterwards")]
    private static partial void LogKept(ILogger logger, string keyId, string projectId);

    [LoggerMessage(EventId = 8392, Level = LogLevel.Warning, Message = "Scheduled revoke of key {KeyId} failed: {Reason}")]
    private static partial void LogFailed(ILogger logger, string keyId, string reason);
}

public sealed class ListInheritedAccessEndpoint(RequestAuth auth, InheritedAccess inherited) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(TransferHttp.Root + "/{transferId}/inherited-access");
        AuthenticateInHandler();
        Tags(TransferHttp.Tag);
        Summary("List access inherited with a project");
        Description("After a transfer, lists the keys, OAuth clients, app sign-in clients with their logout URIs, custom domains, webhooks, members and invites that came with the project, and whether the new owner reviewed each. Only the new owner can see it. Requires a user session.");
        Produces<InheritedAccessResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        AccountAccess.WithUserAsync(
            auth,
            HttpContext,
            async user => await inherited.ListAsync(TransferHttp.RouteId(HttpContext), user.UserId, cancellationToken) switch
            {
                InheritedAccessResponse response => Results.Json(response, ServerJson.Options),
                TransferNotFound => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "transfer_not_found", "Transfer not found."),
                SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
            },
            cancellationToken);
}

public sealed class ReviewInheritedAccessEndpoint(RequestAuth auth, InheritedAccess inherited) : Endpoint<ReviewInheritedRequest, IResult>
{
    public override void Configure()
    {
        Post(TransferHttp.Root + "/{transferId}/inherited-access");
        AuthenticateInHandler();
        Tags(TransferHttp.Tag);
        Summary("Review one inherited item");
        Description("Marks an inherited item as kept, or revokes an inherited key now (revoke) or at revokeAt within 30 days (revoke_later) so its users have time to move to a new key. The newest decision counts: keep cancels an earlier revoke_later. Only the new owner can do this. Requires a user session.");
        Produces<InheritedAccessResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override ValueTask<IResult> HandleAsync(ReviewInheritedRequest request, CancellationToken cancellationToken) =>
        AccountAccess.WithUserAsync(auth, HttpContext, user => inherited.ReviewAsync(HttpContext, TransferHttp.RouteId(HttpContext), user, request, cancellationToken), cancellationToken);
}
