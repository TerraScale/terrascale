using TerraScale.Dashboard.Pages.Projects;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Account;

public sealed class AccountTabEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WorkspaceTabEndpoint(scopes)
{
    protected override string TabKey => AccountView.Key;

    protected override ValueTask RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        AccountView.RenderAsync(writer, scope, timeProvider.GetUtcNow(), null, cancellationToken);
}

public sealed class AccountStreamEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, TimeProvider timeProvider)
    : WorkspaceStreamEndpoint(scopes, live)
{
    protected override string TabKey => AccountView.Key;

    protected override bool Accepts(DashboardLiveEvent live, WorkspaceView view) => AccountView.Relevant(live);

    protected override ValueTask RenderAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        WorkspaceView view,
        DashboardLiveEvent? trigger,
        CancellationToken cancellationToken) =>
        AccountView.RenderAsync(writer, scope, timeProvider.GetUtcNow(), null, cancellationToken);
}

public sealed class AccountProfileEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => AccountView.Key;

    protected override string ActionPath => "profile";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        var name = form["name"].Trim();
        if (name.Length is 0 or > AccountView.MaxNameLength)
        {
            return WorkspaceResponses.Invalid($"Display names use 1 to {AccountView.MaxNameLength} characters.");
        }

        var updated = await scope.Client.Auth.UpdateMeAsync(name, cancellationToken);
        return updated switch
        {
            UserInfo => DatastarResults.Redirect(DashboardTabs.PageUrl(AccountView.Key, scope.ProjectId)),
            ApiFailure failure => WorkspaceResponses.Failure(failure, AccountView.For(scope, timeProvider)),
        };
    }
}

public sealed class AccountPasswordEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => AccountView.Key;

    protected override string ActionPath => "password";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        var current = form.Raw("current");
        var password = form.Raw("password");
        if (current.Length == 0)
        {
            return WorkspaceResponses.Invalid("Enter your current password.");
        }

        if (password.Length is < AccountView.MinPasswordLength or > AccountView.MaxPasswordLength)
        {
            return WorkspaceResponses.Invalid($"New passwords use {AccountView.MinPasswordLength} to {AccountView.MaxPasswordLength} characters.");
        }

        if (!string.Equals(password, form.Raw("confirm"), StringComparison.Ordinal))
        {
            return WorkspaceResponses.Invalid("The new password and its confirmation do not match.");
        }

        var changed = await scope.Client.Auth.ChangePasswordAsync(current, password, cancellationToken);
        return changed switch
        {
            PasswordChangedResponse result => WorkspaceResponses.Success(
                "Password changed",
                result.RevokedSessions switch
                {
                    0 => "Your password was updated. No other sessions were signed in.",
                    1 => "Your password was updated and 1 other session was signed out.",
                    var count => $"Your password was updated and {count} other sessions were signed out.",
                },
                AccountView.For(scope, timeProvider),
                AccountView.PasswordFormId),
            ApiFailure failure => WorkspaceResponses.Failure(failure, AccountView.For(scope, timeProvider)),
        };
    }
}

public sealed class AccountResendVerificationEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => AccountView.Key;

    protected override string ActionPath => "verification/resend";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        var resent = await scope.Client.Auth.ResendVerificationAsync(cancellationToken);
        return resent switch
        {
            ResendVerificationResponse { AlreadyVerified: true } => DatastarResults.Redirect(DashboardTabs.PageUrl(AccountView.Key, scope.ProjectId)),
            ResendVerificationResponse => WorkspaceResponses.Success(
                "Verification email sent",
                $"Check {scope.User.Email} for a new verification link. It expires in 24 hours.",
                AccountView.For(scope, timeProvider)),
            ApiFailure failure => WorkspaceResponses.Failure(failure, AccountView.For(scope, timeProvider)),
        };
    }
}

public sealed class AccountRevokeSessionEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => AccountView.Key;

    protected override string ActionPath => "sessions/revoke";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        var sessionId = form["sessionId"];
        if (sessionId.Length == 0)
        {
            return WorkspaceResponses.Invalid("Choose a session to revoke.");
        }

        var revoked = await scope.Client.Auth.RevokeSessionAsync(sessionId, cancellationToken);
        return revoked switch
        {
            DeletedResponse => WorkspaceResponses.Success("Session revoked", "That session was signed out.", AccountView.For(scope, timeProvider)),
            ApiFailure failure => WorkspaceResponses.Failure(failure, AccountView.For(scope, timeProvider)),
        };
    }
}

public sealed class AccountRevokeOtherSessionsEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => AccountView.Key;

    protected override string ActionPath => "sessions/revoke-others";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        var listed = await scope.Client.Auth.ListSessionsAsync(cancellationToken);
        return listed switch
        {
            IReadOnlyList<AccountSession> sessions => await RevokeOthersAsync(scope, sessions, cancellationToken),
            ApiFailure failure => WorkspaceResponses.Failure(failure, AccountView.For(scope, timeProvider)),
        };
    }

    private async ValueTask<DatastarResponse> RevokeOthersAsync(
        DashboardTabScope scope,
        IReadOnlyList<AccountSession> sessions,
        CancellationToken cancellationToken)
    {
        var revoked = 0;
        foreach (var session in sessions.Where(static session => !session.Current))
        {
            var outcome = await scope.Client.Auth.RevokeSessionAsync(session.Id, cancellationToken);
            if (outcome is ApiFailure failure)
            {
                return WorkspaceResponses.Failure(failure, AccountView.For(scope, timeProvider));
            }

            revoked++;
        }

        return WorkspaceResponses.Success(
            "Other sessions signed out",
            revoked == 1 ? "1 other session was signed out." : $"{revoked} other sessions were signed out.",
            AccountView.For(scope, timeProvider));
    }
}

public sealed class AccountLogoutAllEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => AccountView.Key;

    protected override string ActionPath => "sessions/logout-all";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        var revoked = await scope.Client.Auth.LogoutAllAsync(cancellationToken);
        return revoked switch
        {
            SessionsRevokedResponse => SignedOut(DashboardUrls.Login),
            ApiFailure failure => WorkspaceResponses.Failure(failure, AccountView.For(scope, timeProvider)),
        };
    }

    private DatastarResponse SignedOut(string destination)
    {
        DashboardSession.SignOut(HttpContext);
        return DatastarResults.Redirect(destination);
    }
}

public sealed class AccountDeleteEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => AccountView.Key;

    protected override string ActionPath => "delete";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(form["confirm"].Trim(), scope.User.Email.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return WorkspaceResponses.Invalid("Type your account email exactly to confirm deletion.");
        }

        var deleted = await scope.Client.Auth.DeleteMeAsync(cancellationToken);
        return deleted switch
        {
            AccountDeletedResponse => Deleted(),
            ApiFailure failure => WorkspaceResponses.Failure(failure, AccountView.For(scope, timeProvider)),
        };
    }

    private DatastarResponse Deleted()
    {
        DashboardSession.SignOut(HttpContext);
        return DatastarResults.Redirect("/");
    }
}
