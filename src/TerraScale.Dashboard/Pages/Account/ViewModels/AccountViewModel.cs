using System.Text.Json;
using TerraScale.Dashboard.Pages.Account.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Account.ViewModels;

public sealed class AccountViewModel(TimeProvider timeProvider)
{
    public async ValueTask<AccountTabModel> LoadAsync(
        DashboardTabScope scope,
        DashboardError? actionError,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var listedTask = scope.Client.Auth.ListSessionsAsync(cancellationToken);
        var mfaTask = scope.Client.Auth.GetMfaStatusAsync(cancellationToken);
        var socialTask = scope.Client.Auth.ListSocialIdentitiesAsync(cancellationToken);
        await Task.WhenAll(listedTask, mfaTask, socialTask);
        var (sessions, error) = UnwrapSessions(await listedTask, actionError);
        var mfa = await mfaTask switch
        {
            MfaStatus status => status,
            ApiFailure => null,
        };
        var social = await socialTask switch
        {
            SocialIdentityList identities => identities,
            ApiFailure => null,
        };
        return new AccountTabModel(
            scope.User,
            scope.ProjectId,
            sessions,
            new EmailVerificationBannerModel(scope.User, scope.ProjectId),
            new MfaPanelModel(scope.User.Id, scope.ProjectId, mfa),
            new ConnectedAccountsPanelModel(scope.User.Id, scope.ProjectId, social),
            error,
            timeProvider.GetUtcNow());
    }

    public static async ValueTask<AccountCommandOutcome> UpdateProfileAsync(
        TerraScaleClient sdk,
        string? projectId,
        UpdateProfileInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        var name = input.Name.Trim();
        if (name.Length is 0 or > AccountRoutes.MaxNameLength)
        {
            return new AccountValidationFailed($"Display names use 1 to {AccountRoutes.MaxNameLength} characters.");
        }

        return await sdk.Auth.UpdateMeAsync(name, cancellationToken) switch
        {
            UserInfo => new AccountRedirected(AccountRoutes.PageUrl(projectId)),
            ApiFailure failure => new AccountApiFailed(failure),
        };
    }

    public static async ValueTask<AccountCommandOutcome> ChangePasswordAsync(
        TerraScaleClient sdk,
        ChangePasswordInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        if (input.CurrentPassword.Length == 0)
        {
            return new AccountValidationFailed("Enter your current password.");
        }

        if (input.NewPassword.Length is < PasswordPolicy.MinLength or > PasswordPolicy.MaxLength)
        {
            return new AccountValidationFailed($"New passwords use {PasswordPolicy.MinLength} to {PasswordPolicy.MaxLength} characters.");
        }

        if (!string.Equals(input.NewPassword, input.ConfirmPassword, StringComparison.Ordinal))
        {
            return new AccountValidationFailed("The new password and its confirmation do not match.");
        }

        return await sdk.Auth.ChangePasswordAsync(input.CurrentPassword, input.NewPassword, cancellationToken) switch
        {
            PasswordChangedResponse result => new AccountMutated(
                "Password changed",
                result.RevokedSessions switch
                {
                    0 => "Your password was updated. No other sessions were signed in.",
                    1 => "Your password was updated and 1 other session was signed out.",
                    var count => $"Your password was updated and {count} other sessions were signed out.",
                },
                AccountRoutes.PasswordFormId),
            ApiFailure failure => new AccountApiFailed(failure),
        };
    }

    public static async ValueTask<AccountCommandOutcome> ResendVerificationAsync(
        TerraScaleClient sdk,
        string email,
        string? projectId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(email);
        return await sdk.Auth.ResendVerificationAsync(cancellationToken) switch
        {
            ResendVerificationResponse { AlreadyVerified: true } => new AccountRedirected(AccountRoutes.PageUrl(projectId)),
            ResendVerificationResponse => new AccountMutated(
                "Verification email sent",
                $"Check {email} for a new verification link. It expires in 24 hours."),
            ApiFailure failure => new AccountApiFailed(failure),
        };
    }

    public static async ValueTask<AccountCommandOutcome> RevokeSessionAsync(
        TerraScaleClient sdk,
        string sessionId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(sessionId);
        if (sessionId.Length == 0)
        {
            return new AccountValidationFailed("Choose a session to revoke.");
        }

        return await sdk.Auth.RevokeSessionAsync(sessionId, cancellationToken) switch
        {
            DeletedResponse => new AccountMutated("Session revoked", "That session was signed out."),
            ApiFailure failure => new AccountApiFailed(failure),
        };
    }

    public static async ValueTask<AccountCommandOutcome> RevokeOtherSessionsAsync(
        TerraScaleClient sdk,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        return await sdk.Auth.ListSessionsAsync(cancellationToken) switch
        {
            IReadOnlyList<AccountSession> sessions => await RevokeOthersAsync(sdk, sessions, cancellationToken),
            ApiFailure failure => new AccountApiFailed(failure),
        };
    }

    public static async ValueTask<AccountCommandOutcome> LogoutAllAsync(
        TerraScaleClient sdk,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        return await sdk.Auth.LogoutAllAsync(cancellationToken) switch
        {
            SessionsRevokedResponse => new AccountRedirected(DashboardUrls.Login, SignOut: true),
            ApiFailure failure => new AccountApiFailed(failure),
        };
    }

    public static async ValueTask<AccountCommandOutcome> DeleteAccountAsync(
        TerraScaleClient sdk,
        DeleteAccountInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        if (!string.Equals(input.Confirmation.Trim(), input.AccountEmail.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return new AccountValidationFailed("Type your account email exactly to confirm deletion.");
        }

        return await sdk.Auth.DeleteMeAsync(cancellationToken) switch
        {
            AccountDeletedResponse => new AccountRedirected("/", SignOut: true),
            ApiFailure failure => new AccountApiFailed(failure),
        };
    }

    public static async ValueTask<AccountExportOutcome> ExportAsync(
        TerraScaleClient sdk,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        return await sdk.Auth.ExportAccountDataAsync(cancellationToken) switch
        {
            AccountDataExport document => new AccountExportReady(document, AccountRoutes.ExportFileName),
            ApiFailure failure => new AccountExportFailed(failure),
        };
    }

    public static byte[] SerializeExport(AccountDataExport document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return JsonSerializer.SerializeToUtf8Bytes(document, WorkspaceJson.Pretty);
    }

    private static async ValueTask<AccountCommandOutcome> RevokeOthersAsync(
        TerraScaleClient sdk,
        IReadOnlyList<AccountSession> sessions,
        CancellationToken cancellationToken)
    {
        var others = sessions.Where(static session => !session.Current).ToArray();
        var revoked = 0;
        foreach (var session in others)
        {
            if (FailureOf(await sdk.Auth.RevokeSessionAsync(session.Id, cancellationToken)) is { } failure)
            {
                return new AccountRevokePartlyFailed(failure, revoked, others.Length);
            }

            revoked++;
        }

        return new AccountMutated(
            "Other sessions signed out",
            revoked == 1 ? "1 other session was signed out." : $"{revoked} other sessions were signed out.");
    }

    private static (IReadOnlyList<AccountSession> Items, DashboardError? Error) UnwrapSessions(
        ListSessionsOutcome outcome,
        DashboardError? actionError) => outcome switch
    {
        IReadOnlyList<AccountSession> items => ([.. items.OrderByDescending(static session => session.Current).ThenByDescending(static session => session.CreatedAt)], actionError),
        ApiFailure failure => ([], actionError ?? DashboardErrorMapper.Map(failure)),
    };

    private static ApiFailure? FailureOf(RevokeSessionOutcome outcome) => outcome switch
    {
        DeletedResponse => null,
        ApiFailure failure => failure,
    };
}
