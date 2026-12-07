using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Auth;

namespace TerraScale.Server.Infrastructure;

public sealed partial class SystemStore
{
    private const int AccountProjectPageSize = 100;
    private const int MaxAccountProjectPages = 1000;

    private readonly union UserDocOutcome(StoredDocument, UserNotFound, SystemStorageError);

    private readonly union AccountProjectsOutcome(int, SystemConflict, SystemBusy, SystemStorageError);

    public readonly union OwnedProjectIdsOutcome(string[], SystemStorageError);

    public async ValueTask<OwnedProjectIdsOutcome> ListOwnedProjectIdsAsync(string userId, CancellationToken cancellationToken)
    {
        var ids = new List<string>();
        var filter = new FilterNode(FilterOperator.Eq, "owner_id", ToElement(userId));
        for (var page = 0; page < MaxAccountProjectPages; page++)
        {
            var found = await engine.QueryAsync(
                SystemDb,
                ProjectsCol,
                new QueryRequest(Where: filter, Select: ["id"], Limit: AccountProjectPageSize, Offset: ids.Count, IncludeTotal: false),
                cancellationToken);
            switch (found)
            {
                case QueryResponse response:
                    ids.AddRange(response.Items.Select(static doc => doc.Id));
                    if (response.Items.Count < AccountProjectPageSize)
                    {
                        return ids.ToArray();
                    }

                    break;
                case CollectionNotFound nf:
                    return new SystemStorageError(nf.Name);
                case EngineValidationFailure v:
                    return new SystemStorageError(v.Message);
                case StorageFailure s:
                    return new SystemStorageError(s.Detail);
            }
        }

        return ids.ToArray();
    }

    public async ValueTask<PasswordChangeOutcome> ChangePasswordAsync(
        string userId,
        string? currentToken,
        ChangePasswordRequest request,
        CancellationToken cancellationToken)
    {
        if (request.CurrentPassword is not { Length: > 0 and <= MaxPasswordLength } currentPassword)
        {
            return new SystemValidation("currentPassword is required.");
        }
        if (request.NewPassword is not { Length: >= AccountRules.MinPasswordLength and <= MaxPasswordLength } newPassword)
        {
            return new SystemValidation(
                $"newPassword must be between {AccountRules.MinPasswordLength} and {MaxPasswordLength} characters.");
        }

        var user = await LoadUserDocAsync(userId, cancellationToken);
        return user switch
        {
            StoredDocument doc when GetOptionalString(doc, "password_hash") is not { Length: > 0 } =>
                new SystemValidation("Password sign-in is not enabled for this account."),
            StoredDocument doc => await VerifyAndReplacePasswordAsync(doc, currentPassword, newPassword, currentToken, cancellationToken),
            UserNotFound missing => missing,
            SystemStorageError s => s,
        };
    }

    public async ValueTask<ProfileUpdateOutcome> UpdateProfileAsync(string userId, UpdateProfileRequest request, CancellationToken cancellationToken)
    {
        if (AccountRules.NormalizeDisplayName(request.Name) is not { } name)
        {
            return new SystemValidation(AccountRules.DisplayNameError);
        }

        var updated = await engine.UpdateDocumentAsync(
            SystemDb,
            UsersCol,
            userId,
            BuildJson(new Dictionary<string, object?> { ["name"] = name }),
            partial: true,
            cancellationToken: cancellationToken);
        return updated switch
        {
            StoredDocument doc => ToUserInfo(doc),
            DocumentNotFound => new UserNotFound(userId),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemValidation(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<AccountDeleteOutcome> DeleteAccountAsync(string userId, CancellationToken cancellationToken)
    {
        var platform = await engine.GetDocumentAsync(SystemDb, ProjectsCol, PlatformIdentity.ProjectId, cancellationToken: cancellationToken);
        return platform switch
        {
            StoredDocument doc when IsOwnedBy(doc, userId) => new SystemConflict(
                "The platform owner account cannot be deleted while it owns the internal terrascale project."),
            StoredDocument => await DeleteAccountDataAsync(userId, cancellationToken),
            DocumentNotFound => await DeleteAccountDataAsync(userId, cancellationToken),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<AccountDeleteOutcome> DeleteAccountDataAsync(string userId, CancellationToken cancellationToken)
    {
        var projects = await DeleteOwnedProjectsAsync(userId, cancellationToken);
        return projects switch
        {
            int deletedProjects => await DeleteUserDocAsync(userId, deletedProjects, cancellationToken),
            SystemConflict conflict => conflict,
            SystemBusy busy => busy,
            SystemStorageError s => s,
        };
    }

    private async ValueTask<PasswordChangeOutcome> VerifyAndReplacePasswordAsync(
        StoredDocument userDoc,
        string currentPassword,
        string newPassword,
        string? currentToken,
        CancellationToken cancellationToken)
    {
        var verified = await crypto.VerifyPasswordAsync(GetString(userDoc, "password_hash"), currentPassword, cancellationToken);
        return verified switch
        {
            bool matched when matched => await StorePasswordAsync(userDoc.Id, newPassword, currentToken, cancellationToken),
            bool => new WrongPassword("The current password is incorrect."),
            PasswordWorkBusy busy => new AuthBusy(busy.RetryAfter),
        };
    }

    private async ValueTask<PasswordChangeOutcome> StorePasswordAsync(
        string userId,
        string newPassword,
        string? currentToken,
        CancellationToken cancellationToken)
    {
        var hashed = await crypto.HashPasswordAsync(newPassword, cancellationToken);
        return hashed switch
        {
            string hash => await PersistPasswordHashAsync(userId, hash, currentToken, cancellationToken),
            PasswordWorkBusy busy => new AuthBusy(busy.RetryAfter),
        };
    }

    private async ValueTask<PasswordChangeOutcome> PersistPasswordHashAsync(
        string userId,
        string hash,
        string? currentToken,
        CancellationToken cancellationToken)
    {
        var updated = await engine.UpdateDocumentAsync(
            SystemDb,
            UsersCol,
            userId,
            BuildJson(new Dictionary<string, object?>
            {
                ["password_hash"] = hash,
                [FailedLoginAttemptsField] = 0L,
                [LoginLockedUntilField] = null,
            }),
            partial: true,
            cancellationToken: cancellationToken);
        return updated switch
        {
            StoredDocument => await RevokeOtherSessionsAfterPasswordChangeAsync(userId, currentToken, cancellationToken),
            DocumentNotFound => new UserNotFound(userId),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<PasswordChangeOutcome> RevokeOtherSessionsAfterPasswordChangeAsync(
        string userId,
        string? currentToken,
        CancellationToken cancellationToken)
    {
        var revoked = await RevokeAllSessionsAsync(userId, currentToken, cancellationToken);
        return revoked switch
        {
            int count => new PasswordChangedResponse(true, count),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<UserDocOutcome> LoadUserDocAsync(string userId, CancellationToken cancellationToken)
    {
        var found = await engine.GetDocumentAsync(SystemDb, UsersCol, userId, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument doc => doc,
            DocumentNotFound => new UserNotFound(userId),
            EngineValidationFailure => new UserNotFound(userId),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<AccountProjectsOutcome> DeleteOwnedProjectsAsync(string userId, CancellationToken cancellationToken)
    {
        var deleted = 0;
        for (var page = 0; page < MaxAccountProjectPages; page++)
        {
            var listed = await ListOwnedProjectBatchAsync(userId, cancellationToken);
            if (listed is SystemStorageError listFailure)
            {
                return listFailure;
            }

            var batch = listed is IReadOnlyList<StoredDocument> docs ? docs : [];
            if (batch.Count == 0)
            {
                return deleted;
            }

            foreach (var project in batch)
            {
                var outcome = await DeleteProjectAsync(project.Id, cancellationToken);
                var failure = outcome switch
                {
                    bool => (AccountProjectsOutcome?)null,
                    SystemNotFound => null,
                    SystemConflict conflict => conflict,
                    SystemBusy busy => busy,
                    SystemStorageError s => s,
                };
                if (failure is { } stop)
                {
                    return stop;
                }

                deleted++;
            }
        }

        return new SystemStorageError("Account owns too many projects to delete in one request.");
    }

    private async ValueTask<DocumentPageOutcome> ListOwnedProjectBatchAsync(string userId, CancellationToken cancellationToken)
    {
        var found = await engine.QueryAsync(
            SystemDb,
            ProjectsCol,
            new QueryRequest(Where: new FilterNode(FilterOperator.Eq, "owner_id", ToElement(userId)), Limit: AccountProjectPageSize),
            cancellationToken);
        return found switch
        {
            QueryResponse resp => (IReadOnlyList<StoredDocument>)resp.Items,
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<AccountDeleteOutcome> DeleteUserDocAsync(string userId, int deletedProjects, CancellationToken cancellationToken)
    {
        var deleted = await engine.DeleteDocumentAsync(SystemDb, UsersCol, userId, cancellationToken);
        return deleted switch
        {
            DocumentDeleted => new AccountDeletedResponse(userId, deletedProjects),
            DocumentNotFound => new UserNotFound(userId),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }
}
