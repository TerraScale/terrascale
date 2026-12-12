using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Features.Tiering;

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
        var deleted = await authLedger.UserDeletionAsync(userId, cancellationToken);
        return deleted switch
        {
            UserDeletedAt deletion => await EraseRecordedAccountAsync(userId, deletion.At, cancellationToken),
            UserNotDeleted => false,
            SystemStorageError s => s,
        };
    }

    private async ValueTask<DeletedAccountEraseOutcome> EraseRecordedAccountAsync(string userId, DateTimeOffset deletedAt, CancellationToken cancellationToken)
    {
        var user = await LoadUserDocAsync(userId, cancellationToken);
        return user switch
        {
            StoredDocument doc => await EraseInvitesOwnedThenUserAsync(doc, deletedAt, cancellationToken),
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

    private async ValueTask<DeletedAccountEraseOutcome> EraseInvitesOwnedThenUserAsync(StoredDocument user, DateTimeOffset deletedAt, CancellationToken cancellationToken)
    {
        var userId = user.Id;
        if (await ErasePendingInvitesAsync(user, deletedAt, cancellationToken) is { } inviteFailure)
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

    private async ValueTask<SystemStorageError?> ErasePendingInvitesAsync(StoredDocument user, DateTimeOffset? deletedAt, CancellationToken cancellationToken)
    {
        var creator = new FilterNode(FilterOperator.Eq, CredentialAuthor.UserField, ToElement(user.Id));
        var identity = creator;
        if (ToUserInfo(user) is { EmailVerified: true, Email.Length: > 0 } verified)
        {
            var recipient = new FilterNode(FilterOperator.Eq, "email", ToElement(verified.Email));
            if (deletedAt is { } cutoff)
            {
                recipient = new FilterNode(FilterOperator.And, Children:
                [
                    recipient,
                    new FilterNode(FilterOperator.Lte, "created_at", ToElement(SystemDocuments.Timestamp(cutoff))),
                ]);
            }

            identity = new FilterNode(FilterOperator.Or, Children: [creator, recipient]);
        }

        var filter = new FilterNode(FilterOperator.And, Children: [new FilterNode(FilterOperator.IsNull, "accepted_at"), identity]);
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
                CollectionNotFound nf => new SystemStorageError(nf.Name),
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

        return new SystemStorageError("Account invitation cleanup exceeded the page limit. Retry the deletion.");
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
                CollectionNotFound nf => new SystemStorageError(nf.Name),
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
