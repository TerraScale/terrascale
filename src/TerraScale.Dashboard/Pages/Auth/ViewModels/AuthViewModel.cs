using TerraScale.Dashboard.Pages.Auth.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Auth.ViewModels;

public static class AuthViewModel
{
    public static DashboardError Missing(string message) =>
        new("Check the details", message, StatusCodes.Status400BadRequest, DashboardTones.Warn, ApiErrorCodes.ValidationError);

    public static async ValueTask<LoginSubmitOutcome> LoginAsync(
        TerraScaleClient client,
        string email,
        string password,
        string next,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(email);
        ArgumentNullException.ThrowIfNull(password);
        ArgumentNullException.ThrowIfNull(next);
        if (email.Length == 0 || password.Length == 0)
        {
            return new AuthFailed(Missing("Enter your email and password."));
        }

        return await client.Auth.LoginAsync(email, password, cancellationToken) switch
        {
            AuthResponse signedIn => new AuthSignedIn(signedIn.Token, next),
            MfaChallengeRequired challenge => new AuthMfaRequired(challenge.ChallengeToken, next),
            ApiFailure failure => new AuthFailed(DashboardErrorMapper.Map(failure)),
        };
    }

    public static async ValueTask<RegisterSubmitOutcome> RegisterAsync(
        TerraScaleClient client,
        string name,
        string email,
        string password,
        string next,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(email);
        ArgumentNullException.ThrowIfNull(password);
        ArgumentNullException.ThrowIfNull(next);
        if (name.Length == 0 || email.Length == 0 || password.Length == 0)
        {
            return new AuthFailed(Missing("Enter your name, email and a password."));
        }

        return await client.Auth.RegisterAsync(email, password, name, cancellationToken) switch
        {
            AuthResponse registered => new AuthSignedIn(registered.Token, next),
            ApiFailure { StatusCode: StatusCodes.Status409Conflict } failure => new AuthFailed(DashboardErrorMapper.Map(failure) with
            {
                Title = "Email already registered",
                Message = "Sign in with this address or use a different email to create an account.",
            }),
            ApiFailure failure => new AuthFailed(DashboardErrorMapper.Map(failure)),
        };
    }

    public static async ValueTask<bool> LogoutAsync(TerraScaleClient client, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        return await client.Auth.LogoutAsync(cancellationToken) switch
        {
            LogoutResponse response => response.SignedOut,
            ApiFailure => false,
        };
    }

    public static async ValueTask<ForgotPasswordFlowOutcome> ForgotPasswordAsync(
        TerraScaleClient client,
        string email,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(email);
        if (email.Length == 0)
        {
            return new AuthFailed(Missing("Enter the email address of your account."));
        }

        return await client.Auth.ForgotPasswordAsync(email, cancellationToken) switch
        {
            ForgotPasswordResponse => new ForgotPasswordSent("If an account exists for that email, check your inbox and spam folder shortly for a password reset link."),
            ApiFailure failure => new AuthFailed(DashboardErrorMapper.Map(failure)),
        };
    }

    public static async ValueTask<PasswordlessRequestOutcome> RequestLoginCodeAsync(
        TerraScaleClient client,
        string email,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(email);
        if (email.Length == 0)
        {
            return new AuthFailed(Missing("Enter the email address of your account."));
        }

        return await client.Auth.RequestLoginCodeAsync(email, cancellationToken) switch
        {
            LoginCodeRequestedResponse => new PasswordlessRequestSent("If that email is registered, check your inbox for a sign-in code."),
            ApiFailure failure => new AuthFailed(DashboardErrorMapper.Map(failure)),
        };
    }

    public static async ValueTask<LoginSubmitOutcome> VerifyLoginCodeAsync(
        TerraScaleClient client,
        string email,
        string code,
        string next,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(email);
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(next);
        if (email.Length == 0)
        {
            return new AuthFailed(Missing("Enter your email address."));
        }

        if (code.Length == 0)
        {
            return new AuthFailed(Missing("Enter the 6-digit code from your email."));
        }

        return await client.Auth.VerifyLoginCodeAsync(email, code, cancellationToken) switch
        {
            AuthResponse signedIn => new AuthSignedIn(signedIn.Token, next),
            MfaChallengeRequired challenge => new AuthMfaRequired(challenge.ChallengeToken, next),
            ApiFailure failure => new AuthFailed(DashboardErrorMapper.Map(failure)),
        };
    }

    public static async ValueTask<PasswordlessRequestOutcome> RequestMagicLinkAsync(
        TerraScaleClient client,
        string email,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(email);
        if (email.Length == 0)
        {
            return new AuthFailed(Missing("Enter the email address of your account."));
        }

        return await client.Auth.RequestMagicLinkAsync(email, cancellationToken) switch
        {
            MagicLinkRequestedResponse => new PasswordlessRequestSent("If that email is registered, check your inbox for a sign-in link."),
            ApiFailure failure => new AuthFailed(DashboardErrorMapper.Map(failure)),
        };
    }

    public static async ValueTask<LoginSubmitOutcome> VerifyMagicLinkAsync(
        TerraScaleClient client,
        string token,
        string next,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(next);
        if (token.Length == 0)
        {
            return new AuthFailed(Missing("Open the sign-in link from your email, or request a new one."));
        }

        return await client.Auth.VerifyMagicLinkAsync(token, cancellationToken) switch
        {
            AuthResponse signedIn => new AuthSignedIn(signedIn.Token, next),
            MfaChallengeRequired challenge => new AuthMfaRequired(challenge.ChallengeToken, next),
            ApiFailure failure => new AuthFailed(DashboardErrorMapper.Map(failure)),
        };
    }

    public static async ValueTask<ResetPasswordFlowOutcome> ResetPasswordAsync(
        TerraScaleClient client,
        string token,
        string password,
        string confirm,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(password);
        ArgumentNullException.ThrowIfNull(confirm);
        if (token.Length == 0)
        {
            return new PasswordResetMissingToken();
        }

        if (password.Length is < PasswordPolicy.MinLength or > PasswordPolicy.MaxLength)
        {
            return new AuthFailed(Missing($"New passwords use {PasswordPolicy.MinLength} to {PasswordPolicy.MaxLength} characters."));
        }

        if (!string.Equals(password, confirm, StringComparison.Ordinal))
        {
            return new AuthFailed(Missing("The new password and its confirmation do not match."));
        }

        return await client.Auth.ResetPasswordAsync(token, password, cancellationToken) switch
        {
            PasswordResetResponse => new PasswordResetDone(),
            ApiFailure failure => new AuthFailed(DashboardErrorMapper.Map(failure)),
        };
    }

    public static async ValueTask<VerifyEmailFlowOutcome> VerifyEmailAsync(
        TerraScaleClient client,
        string token,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(token);
        if (token.Length == 0)
        {
            return new EmailVerifyMissingToken();
        }

        return await client.Auth.VerifyEmailAsync(token, cancellationToken) switch
        {
            EmailVerifiedResponse => new EmailVerifiedDone(),
            ApiFailure failure => new AuthFailed(DashboardErrorMapper.Map(failure)),
        };
    }

    public static async ValueTask<MfaSubmitOutcome> CompleteMfaAsync(
        TerraScaleClient client,
        string challengeToken,
        string code,
        string next,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(challengeToken);
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(next);
        if (code.Length == 0)
        {
            return new AuthFailed(Missing("Enter your authenticator code or a recovery code."));
        }

        return await client.Auth.CompleteMfaChallengeAsync(challengeToken, code, cancellationToken) switch
        {
            AuthResponse signedIn => new AuthSignedIn(signedIn.Token, next),
            ApiFailure failure => failure is Unauthorized { Code: ApiErrorCodes.InvalidMfaChallenge }
                ? new MfaChallengeExpired(DashboardErrorMapper.Map(failure) with { Title = "Sign in again" })
                : new AuthFailed(DashboardErrorMapper.Map(failure)),
        };
    }

    public static async ValueTask<ConsentLookupOutcome> LookupConsentAsync(
        IOAuthConsentBridge bridge,
        DashboardUser user,
        string requestToken,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(requestToken);
        if (requestToken.Length == 0)
        {
            return new ConsentFailed(
                "The authorization request is missing. Return to the application and start sign-in again.",
                StatusCodes.Status400BadRequest);
        }

        return await bridge.LookupAsync(user.Id, user.Token, requestToken, cancellationToken) switch
        {
            OAuthConsentView view => new ConsentPrompt(new ConsentPageModel(user, view)),
            OAuthConsentRejected => new ConsentFailed("This authorization request is invalid or expired. Start again from the requesting app.", StatusCodes.Status400BadRequest),
        };
    }
}
