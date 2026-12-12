using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Hosting;
using TerraScale.Server.Features.Auth;

namespace TerraScale.Server.Infrastructure;

public sealed partial class SystemStore
{
    private const int AccountProjectPageSize = 100;
    private const int MaxAccountProjectPages = 1000;

    private readonly union UserDocOutcome(StoredDocument, UserNotFound, SystemStorageError);

    private readonly union AccountProjectsOutcome(int, SystemConflict, SystemBusy, SystemStorageError);

    private readonly union GuardedAccountProjectsOutcome(int, SystemConflict, SystemBusy, SystemStorageError, HostingError);

    internal readonly union GuardedAccountDeleteOutcome(AccountDeletedResponse, UserNotFound, SystemConflict, SystemBusy, SystemStorageError, HostingError);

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
                new QueryRequest(Where: filter, Sort: [new SortSpec("id")], Select: ["id"], Limit: AccountProjectPageSize, Offset: ids.Count, IncludeTotal: false),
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

        return new SystemStorageError("Account owns too many projects to inspect in one request.");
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
        if (AccountRules.ValidNewPassword(request.NewPassword) is not { } newPassword)
        {
            return new SystemValidation(AccountRules.NewPasswordError);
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

    internal readonly record struct AccountDeletionAllowed;

    internal readonly union AccountDeletionCheck(AccountDeletionAllowed, SystemConflict, SystemStorageError);

    internal async ValueTask<AccountDeletionCheck> CheckAccountDeletionAsync(string userId, CancellationToken cancellationToken)
    {
        var platform = await engine.GetDocumentAsync(SystemDb, ProjectsCol, PlatformIdentity.ProjectId, cancellationToken: cancellationToken);
        return platform switch
        {
            StoredDocument doc when IsOwnedBy(doc, userId) => new SystemConflict(
                "The platform owner account cannot be deleted while it owns the internal terrascale project."),
            StoredDocument => new AccountDeletionAllowed(),
            DocumentNotFound => new AccountDeletionAllowed(),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<AccountDeleteOutcome> DeleteAccountAsync(string userId, CancellationToken cancellationToken) =>
        await CheckAccountDeletionAsync(userId, cancellationToken) switch
        {
            AccountDeletionAllowed => await DeleteAccountDataAsync(userId, cancellationToken),
            SystemConflict conflict => conflict,
            SystemStorageError failure => failure,
        };

    internal async ValueTask<GuardedAccountDeleteOutcome> DeleteAccountAsync(
        string userId,
        Func<string, CancellationToken, ValueTask<HostingError?>> beforeDeleteAccount,
        Func<string, CancellationToken, ValueTask<HostingError?>> beforeDeleteProject,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(beforeDeleteAccount);
        ArgumentNullException.ThrowIfNull(beforeDeleteProject);
        return await CheckAccountDeletionAsync(userId, cancellationToken) switch
        {
            AccountDeletionAllowed => await DeleteAccountDataAsync(userId, beforeDeleteAccount, beforeDeleteProject, cancellationToken),
            SystemConflict conflict => conflict,
            SystemStorageError failure => failure,
        };
    }

    private async ValueTask<AccountDeleteOutcome> DeleteAccountDataAsync(string userId, CancellationToken cancellationToken)
    {
        using var lease = await _ownerProjectGates.AcquireAsync(userId, cancellationToken);
        var projects = await DeleteOwnedProjectsAsync(userId, cancellationToken);
        return projects switch
        {
            int deletedProjects => await DeleteUserDocAsync(userId, deletedProjects, cancellationToken),
            SystemConflict conflict => conflict,
            SystemBusy busy => busy,
            SystemStorageError s => s,
        };
    }

    private async ValueTask<GuardedAccountDeleteOutcome> DeleteAccountDataAsync(
        string userId,
        Func<string, CancellationToken, ValueTask<HostingError?>> beforeDeleteAccount,
        Func<string, CancellationToken, ValueTask<HostingError?>> beforeDeleteProject,
        CancellationToken cancellationToken)
    {
        using var lease = await _ownerProjectGates.AcquireAsync(userId, cancellationToken);
        if (await beforeDeleteAccount(userId, cancellationToken) is { } blocked)
        {
            return blocked;
        }

        var projects = await DeleteOwnedProjectsAsync(userId, beforeDeleteProject, cancellationToken);
        return projects switch
        {
            int deletedProjects => ToGuardedAccountDelete(await DeleteUserDocAsync(userId, deletedProjects, cancellationToken)),
            SystemConflict conflict => conflict,
            SystemBusy busy => busy,
            SystemStorageError s => s,
            HostingError error => error,
        };
    }

    private static GuardedAccountDeleteOutcome ToGuardedAccountDelete(AccountDeleteOutcome outcome) => outcome switch
    {
        AccountDeletedResponse response => response,
        UserNotFound missing => missing,
        SystemConflict conflict => conflict,
        SystemBusy busy => busy,
        SystemStorageError failure => failure,
    };

    private async ValueTask<PasswordChangeOutcome> VerifyAndReplacePasswordAsync(
        StoredDocument userDoc,
        string currentPassword,
        string newPassword,
        string? currentToken,
        CancellationToken cancellationToken)
    {
        var verified = await VerifyCountedPasswordAsync(userDoc, currentPassword, cancellationToken);
        return verified switch
        {
            PasswordAccepted => await StorePasswordAsync(userDoc, newPassword, currentToken, cancellationToken),
            PasswordNotSet => new SystemValidation("Password sign-in is not enabled for this account."),
            WrongPassword wrong => wrong,
            AccountLocked locked => locked,
            AuthThrottled throttled => throttled,
            AuthBusy busy => busy,
            UserNotFound missing => missing,
            SystemStorageError s => s,
        };
    }

    private async ValueTask<PasswordChangeOutcome> StorePasswordAsync(
        StoredDocument userDoc,
        string newPassword,
        string? currentToken,
        CancellationToken cancellationToken)
    {
        var hashed = await crypto.HashPasswordAsync(newPassword, cancellationToken);
        return hashed switch
        {
            string hash => ForgetGuessesAfter(await ReplacePasswordHashAsync(userDoc.Id, GetString(userDoc, "password_hash"), hash, currentToken, cancellationToken), GetString(userDoc, "email")),
            PasswordWorkBusy busy => new AuthBusy(busy.RetryAfter),
        };
    }

    private PasswordChangeOutcome ForgetGuessesAfter(PasswordChangeOutcome changed, string email)
    {
        if (changed is PasswordChangedResponse)
        {
            authFailures.ForgetGuesses(email);
        }

        return changed;
    }

    private async ValueTask<PasswordChangeOutcome> RevokeOtherSessionsAfterPasswordChangeAsync(
        string userId,
        string? keepSessionId,
        CancellationToken cancellationToken)
    {
        var revoked = await DeleteRevokedSessionsAsync(userId, keepSessionId, cancellationToken);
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

    private async ValueTask<GuardedAccountProjectsOutcome> DeleteOwnedProjectsAsync(
        string userId,
        Func<string, CancellationToken, ValueTask<HostingError?>> beforeDeleteProject,
        CancellationToken cancellationToken)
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
                var outcome = await DeleteProjectAsync(project.Id, beforeDeleteProject, cancellationToken);
                if (ToGuardedProjectFailure(outcome) is { } stop)
                {
                    return stop;
                }

                deleted++;
            }
        }

        return new SystemStorageError("Account owns too many projects to delete in one request.");
    }

    private static GuardedAccountProjectsOutcome? ToGuardedProjectFailure(GuardedProjectDeleteOutcome outcome) => outcome switch
    {
        bool => null,
        SystemNotFound => null,
        SystemConflict conflict => conflict,
        SystemBusy busy => busy,
        SystemStorageError s => s,
        HostingError error => error,
    };

    private async ValueTask<DocumentPageOutcome> ListOwnedProjectBatchAsync(string userId, CancellationToken cancellationToken)
    {
        var found = await engine.QueryAsync(
            SystemDb,
            ProjectsCol,
            new QueryRequest(Where: new FilterNode(FilterOperator.Eq, "owner_id", ToElement(userId)), Sort: [new SortSpec("id")], Limit: AccountProjectPageSize, IncludeTotal: false),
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
        var user = await LoadUserDocAsync(userId, cancellationToken);
        return user switch
        {
            StoredDocument doc => await DeleteUserAndInvitesAsync(doc, deletedProjects, cancellationToken),
            UserNotFound missing => missing,
            SystemStorageError failure => failure,
        };
    }

    private async ValueTask<AccountDeleteOutcome> DeleteUserAndInvitesAsync(StoredDocument user, int deletedProjects, CancellationToken cancellationToken)
    {
        if (await ErasePendingInvitesAsync(user, null, cancellationToken) is { } failure)
        {
            return failure;
        }

        var userId = user.Id;
        var deleted = await engine.ExecuteTransactionAsync(
            SystemDb,
            new TransactionRequest(
            [
                authLedger.RecordDeletion(userId),
                new TransactionOperation(TransactionOpKind.Delete, UsersCol, userId),
            ]),
            cancellationToken);
        return deleted switch
        {
            TransactionResponse => new AccountDeletedResponse(userId, deletedProjects),
            DocumentNotFound => new UserNotFound(userId),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }
}
