using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Projects.Members;

namespace TerraScale.Server.Infrastructure;

public sealed partial class SystemStore
{
    private const int ExistingUsersBatch = 200;
    private const int InvitePurgePageSize = 200;
    private const int MaxInvitePurgePages = 500;

    public readonly union PasswordSetOutcome(bool, UserNotFound, SystemStorageError);

    public readonly union ExistingUserIdsOutcome(IReadOnlyList<string>, SystemStorageError);

    public async ValueTask<PasswordSetOutcome> HasPasswordAsync(string userId, CancellationToken cancellationToken)
    {
        var user = await LoadUserDocAsync(userId, cancellationToken);
        return user switch
        {
            StoredDocument doc => GetOptionalString(doc, "password_hash") is { Length: > 0 },
            UserNotFound missing => missing,
            SystemStorageError s => s,
        };
    }

    public async ValueTask<SessionSignInOutcome> SessionSignedInAtAsync(string userId, string? token, CancellationToken cancellationToken)
    {
        if (token is not { Length: > 0 })
        {
            return new SessionSignInUnknown();
        }

        var found = await engine.QueryAsync(
            SystemDb,
            SessionsCol,
            new QueryRequest(Where: new FilterNode(FilterOperator.Eq, "token_hash", ToElement(crypto.HashToken(token))), Limit: 1, IncludeTotal: false),
            cancellationToken);
        return found switch
        {
            QueryResponse { Items: [var doc] } when string.Equals(GetOptionalString(doc, "user_id"), userId, StringComparison.Ordinal) => new SessionSignedIn(doc.CreatedAt),
            QueryResponse => new SessionSignInUnknown(),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<ExistingUserIdsOutcome> ExistingUserIdsAsync(IReadOnlyList<string> userIds, CancellationToken cancellationToken)
    {
        var existing = new List<string>();
        foreach (var batch in userIds.Chunk(ExistingUsersBatch))
        {
            var found = await engine.QueryAsync(
                SystemDb,
                UsersCol,
                new QueryRequest(
                    Where: new FilterNode(FilterOperator.In, "id", JsonSerializer.SerializeToElement(batch, ServerJson.Options)),
                    Select: ["id"],
                    Limit: batch.Length,
                    IncludeTotal: false),
                cancellationToken);
            var error = found switch
            {
                QueryResponse response => CollectIds(existing, response),
                CollectionNotFound nf => new SystemStorageError(nf.Name),
                EngineValidationFailure v => new SystemStorageError(v.Message),
                StorageFailure s => new SystemStorageError(s.Detail),
            };
            if (error is { } failure)
            {
                return failure;
            }
        }

        return existing;
    }

    private static SystemStorageError? CollectIds(List<string> ids, QueryResponse response)
    {
        ids.AddRange(response.Items.Select(static doc => doc.Id));
        return null;
    }

    public async ValueTask<DeletedAccountEraseOutcome> EraseDeletedAccountAsync(string userId, CancellationToken cancellationToken)
    {
        var deleted = await authLedger.IsUserDeletedAsync(userId, cancellationToken);
        return deleted switch
        {
            bool recorded when recorded => await EraseRecordedAccountAsync(userId, cancellationToken),
            bool => false,
            SystemStorageError s => s,
        };
    }

    private async ValueTask<DeletedAccountEraseOutcome> EraseRecordedAccountAsync(string userId, CancellationToken cancellationToken)
    {
        var user = await LoadUserDocAsync(userId, cancellationToken);
        return user switch
        {
            StoredDocument doc => await EraseInvitesOwnedThenUserAsync(userId, GetOptionalString(doc, "email"), cancellationToken),
            UserNotFound => await EraseOrphanedOwnedProjectsAsync(userId, cancellationToken),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<DeletedAccountEraseOutcome> EraseOrphanedOwnedProjectsAsync(string userId, CancellationToken cancellationToken)
    {
        var projects = await DeleteOwnedProjectsAsync(userId, cancellationToken);
        return projects switch
        {
            int count => count > 0,
            SystemConflict conflict => new SystemStorageError(conflict.Message),
            SystemBusy busy => new SystemStorageError(busy.Message),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<DeletedAccountEraseOutcome> EraseInvitesOwnedThenUserAsync(string userId, string? email, CancellationToken cancellationToken)
    {
        if (email is { Length: > 0 } address && await ErasePendingInvitesAsync(address, cancellationToken) is { } inviteFailure)
        {
            return inviteFailure;
        }

        var projects = await DeleteOwnedProjectsAsync(userId, cancellationToken);
        return projects switch
        {
            int => await EraseUserRowAsync(userId, cancellationToken),
            SystemConflict conflict => new SystemStorageError(conflict.Message),
            SystemBusy busy => new SystemStorageError(busy.Message),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<SystemStorageError?> ErasePendingInvitesAsync(string email, CancellationToken cancellationToken)
    {
        var filter = new FilterNode(
            FilterOperator.And,
            Children:
            [
                new FilterNode(FilterOperator.IsNull, "accepted_at", JsonSerializer.SerializeToElement(true, ServerJson.Options)),
                new FilterNode(
                    FilterOperator.Or,
                    Children:
                    [
                        new FilterNode(FilterOperator.Eq, "email", ToElement(email)),
                        new FilterNode(FilterOperator.Eq, "invited_by", ToElement(email)),
                    ]),
            ]);
        for (var page = 0; page < MaxInvitePurgePages; page++)
        {
            var found = await engine.QueryAsync(
                SystemDb,
                ProjectTeamStore.InvitesCollection,
                new QueryRequest(Where: filter, Select: ["id"], Limit: InvitePurgePageSize, IncludeTotal: false),
                cancellationToken);
            var step = found switch
            {
                QueryResponse response => await DeleteInviteBatchAsync(response.Items, cancellationToken),
                CollectionNotFound => (InvitePurgeStep)new InvitePurgeDone(),
                EngineValidationFailure v => new SystemStorageError(v.Message),
                StorageFailure s => new SystemStorageError(s.Detail),
            };
            var outcome = step switch
            {
                InvitePurgeMore => (InvitePurgeLoopOutcome?)null,
                InvitePurgeDone => (InvitePurgeLoopOutcome)new InvitePurgeFinished(),
                SystemStorageError failure => failure,
            };
            if (outcome is { } finished)
            {
                return finished switch
                {
                    InvitePurgeFinished => null,
                    SystemStorageError failure => failure,
                };
            }
        }

        return null;
    }

    private async ValueTask<InvitePurgeStep> DeleteInviteBatchAsync(IReadOnlyList<StoredDocument> invites, CancellationToken cancellationToken)
    {
        foreach (var invite in invites)
        {
            var removed = await engine.DeleteDocumentAsync(SystemDb, ProjectTeamStore.InvitesCollection, invite.Id, cancellationToken);
            var error = removed switch
            {
                DocumentDeleted => (SystemStorageError?)null,
                DocumentNotFound => null,
                CollectionNotFound => null,
                ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
                StorageFailure s => new SystemStorageError(s.Detail),
            };
            if (error is { } failure)
            {
                return failure;
            }
        }

        return invites.Count < InvitePurgePageSize ? new InvitePurgeDone() : new InvitePurgeMore();
    }

    private async ValueTask<DeletedAccountEraseOutcome> EraseUserRowAsync(string userId, CancellationToken cancellationToken)
    {
        var removed = await engine.DeleteDocumentAsync(SystemDb, UsersCol, userId, cancellationToken);
        return removed switch
        {
            DocumentDeleted => true,
            DocumentNotFound => false,
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private readonly record struct InvitePurgeMore;

    private readonly record struct InvitePurgeDone;

    private readonly record struct InvitePurgeFinished;

    private readonly union InvitePurgeStep(InvitePurgeMore, InvitePurgeDone, SystemStorageError);

    private readonly union InvitePurgeLoopOutcome(InvitePurgeFinished, SystemStorageError);
}
