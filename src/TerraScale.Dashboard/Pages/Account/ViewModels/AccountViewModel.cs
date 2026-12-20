using TerraScale.Dashboard.Pages.Account.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Account.ViewModels;

public sealed record AccountPageModel(AccountTabModel Tab, DashboardError? SessionsError);

public sealed class AccountViewModel(TimeProvider timeProvider)
{
    public async ValueTask<AccountPageModel> LoadAsync(
        DashboardTabScope scope,
        DashboardError? actionError,
        AccountStepUpRefused? stepUpRefused,
        CancellationToken cancellationToken,
        bool emailChangePending = false)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var listedTask = scope.Client.Auth.ListSessionsAsync(cancellationToken);
        var mfaTask = scope.Client.Auth.GetMfaStatusAsync(cancellationToken);
        var passkeysTask = scope.Client.Auth.ListPasskeysAsync(cancellationToken);
        var socialTask = scope.Client.Auth.ListSocialIdentitiesAsync(cancellationToken);
        var stepUpTask = scope.Client.Auth.GetStepUpRequirementsAsync(cancellationToken);
        await Task.WhenAll(listedTask, mfaTask, passkeysTask, socialTask, stepUpTask);
        var (sessions, sessionsError) = UnwrapSessions(await listedTask);
        var mfa = await mfaTask switch
        {
            MfaStatus status => status,
            ApiFailure => null,
        };
        var passkeys = await passkeysTask switch
        {
            IReadOnlyList<PasskeyInfo> items => items,
            ApiFailure => null,
        };
        var social = await socialTask switch
        {
            SocialIdentityList identities => identities,
            ApiFailure => null,
        };
        var stepUp = await stepUpTask;
        var tab = new AccountTabModel(
            scope.User,
            scope.ProjectId,
            sessions,
            new EmailVerificationBannerModel(scope.User, scope.ProjectId),
            new MfaPanelModel(scope.User.Id, scope.ProjectId, mfa),
            new PasskeysPanelModel(scope.User.Id, scope.ProjectId, passkeys,
                AccountStepUpViewModel.Model("passkey", stepUp, social, scope.ProjectId, stepUpRefused)),
            new ConnectedAccountsPanelModel(scope.User.Id, scope.ProjectId, social),
            AccountStepUpViewModel.Model(AccountRoutes.EmailChangeSection, stepUp, social, scope.ProjectId, stepUpRefused),
            AccountStepUpViewModel.Model(AccountRoutes.DeleteSection, stepUp, social, scope.ProjectId, stepUpRefused),
            AccountStepUpViewModel.Model(AccountRoutes.ExportSection, stepUp, social, scope.ProjectId, stepUpRefused),
            actionError,
            timeProvider.GetUtcNow(),
            emailChangePending);
        return new AccountPageModel(tab, sessionsError);
    }

    public static async ValueTask<AccountCommandOutcome> UpdateProfileAsync(
        TerraScaleClient sdk,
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
            UserInfo info => new AccountIdentityUpdated(info, "Profile saved", "Your display name was updated."),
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
            ApiFailure failure when failure is NotFound { Code: ApiErrorCodes.SessionNotFound } =>
                new AccountMutated("Session already signed out", "That session is no longer active."),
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

    public static async ValueTask<AccountCommandOutcome> ConfirmEmailChangeAsync(
        TerraScaleClient sdk,
        UserInfo current,
        string rawCode,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(rawCode);
        ArgumentNullException.ThrowIfNull(current);
        var confirmationCode = string.Concat(rawCode.Where(static c => !char.IsWhiteSpace(c)));
        if (confirmationCode.Length != 6 || !confirmationCode.All(char.IsAsciiDigit))
        {
            return new AccountValidationFailed("Enter the 6-digit code sent to your new email address.");
        }

        return await sdk.Auth.ConfirmEmailChangeAsync(confirmationCode, cancellationToken) switch
        {
            EmailChangedResponse result => new AccountIdentityUpdated(
                current with { Email = result.Email, EmailVerified = true },
                "Sign-in email changed",
                result.RevokedSessions switch
                {
                    0 => "Your new email is verified. This browser is still signed in.",
                    1 => "Your new email is verified. One other session was signed out.",
                    var count => $"Your new email is verified. {count} other sessions were signed out.",
                },
                AccountRoutes.EmailChangeConfirmFormId),
            ApiFailure failure => new AccountApiFailed(failure, RefreshTab: false),
        };
    }

    public static async ValueTask<AccountCommandOutcome> RenamePasskeyAsync(
        TerraScaleClient sdk,
        RenamePasskeyInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        var name = input.Name.Trim();
        if (input.PasskeyId.Length == 0 || name.Length is 0 or > 80)
        {
            return new AccountValidationFailed("Passkey names use 1 to 80 characters.");
        }

        return await sdk.Auth.RenamePasskeyAsync(input.PasskeyId, name, cancellationToken) switch
        {
            PasskeyInfo => new AccountMutated("Passkey renamed", $"Updated passkey label to {name}."),
            ApiFailure failure => new AccountApiFailed(failure),
        };
    }

    public static async ValueTask<AccountCommandOutcome> DeletePasskeyAsync(
        TerraScaleClient sdk,
        string passkeyId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(passkeyId);
        if (passkeyId.Length == 0)
        {
            return new AccountValidationFailed("Choose a passkey to remove.");
        }

        return await sdk.Auth.DeletePasskeyAsync(passkeyId, cancellationToken) switch
        {
            PasskeyDeletedResponse => new AccountMutated("Passkey removed", "That passkey can no longer sign in to your account."),
            ApiFailure failure => new AccountApiFailed(failure),
        };
    }

    private static async ValueTask<AccountCommandOutcome> RevokeOthersAsync(
        TerraScaleClient sdk,
        IReadOnlyList<AccountSession> sessions,
        CancellationToken cancellationToken)
    {
        var others = sessions.Where(static session => !session.Current).ToArray();
        if (others.Length == 0)
        {
            return new AccountMutated("Other sessions signed out", "0 other sessions were signed out.");
        }

        var outcomes = await Task.WhenAll(others.Select(session => sdk.Auth.RevokeSessionAsync(session.Id, cancellationToken)));
        var revoked = 0;
        ApiFailure? firstFailure = null;
        for (var i = 0; i < outcomes.Length; i++)
        {
            if (FailureOf(outcomes[i]) is { } failure)
            {
                firstFailure ??= failure;
            }
            else
            {
                revoked++;
            }
        }

        if (firstFailure is { } failed)
        {
            return new AccountRevokePartlyFailed(failed, revoked, others.Length);
        }

        return new AccountMutated(
            "Other sessions signed out",
            revoked == 1 ? "1 other session was signed out." : $"{revoked} other sessions were signed out.");
    }

    private static (IReadOnlyList<AccountSession> Items, DashboardError? Error) UnwrapSessions(ListSessionsOutcome outcome) => outcome switch
    {
        IReadOnlyList<AccountSession> items => ([.. items.OrderByDescending(static session => session.Current).ThenByDescending(static session => session.CreatedAt)], null),
        ApiFailure failure => ([], DashboardErrorMapper.Map(failure) with
        {
            Title = "Sessions unavailable",
            Message = "Active sessions could not be loaded. Reload to try again.",
            Tone = DashboardTones.Warn,
        }),
    };

    private static ApiFailure? FailureOf(RevokeSessionOutcome outcome) => outcome switch
    {
        DeletedResponse => null,
        ApiFailure failure when failure is NotFound { Code: ApiErrorCodes.SessionNotFound } => null,
        ApiFailure failure => failure,
    };
}
