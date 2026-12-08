using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Auth;

namespace TerraScale.Server.Infrastructure;

public sealed partial class SystemStore
{
    private const int ExistingUsersBatch = 200;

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
            switch (found)
            {
                case QueryResponse response:
                    existing.AddRange(response.Items.Select(static doc => doc.Id));
                    break;
                case CollectionNotFound nf:
                    return new SystemStorageError(nf.Name);
                case EngineValidationFailure v:
                    return new SystemStorageError(v.Message);
                case StorageFailure s:
                    return new SystemStorageError(s.Detail);
            }
        }

        return existing;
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
            StoredDocument => await EraseOwnedThenUserAsync(userId, cancellationToken),
            UserNotFound => false,
            SystemStorageError s => s,
        };
    }

    private async ValueTask<DeletedAccountEraseOutcome> EraseOwnedThenUserAsync(string userId, CancellationToken cancellationToken)
    {
        var projects = await DeleteOwnedProjectsAsync(userId, cancellationToken);
        return projects switch
        {
            int => await EraseUserRowAsync(userId, cancellationToken),
            SystemConflict conflict => new SystemStorageError(conflict.Message),
            SystemBusy busy => new SystemStorageError(busy.Message),
            SystemStorageError s => s,
        };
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
}
