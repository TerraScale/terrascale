using TerraScale.Dashboard.Pages.Auth.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Auth.ViewModels;

public static class AuthViewModel
{
    private const string NameMissing = "Enter your name.";
    private const string EmailMissing = "Enter your email address.";
    private const string EmailIncomplete = "Enter a complete email address, like you@example.com.";
    private const string PasswordMissing = "Enter your password.";
    private const string PasswordEasy = "This password is too easy to guess. Avoid common passwords and sequences like 12345678.";
    private const string CodeMissing = "Enter the 6-digit code from the email.";
    private const string CodeWrong = "This code is wrong, already used or expired. Use the newest code, or get a new one below.";
    private const string MfaCodeMissing = "Enter the 6 digits from your app, or a recovery code.";
    private const string MfaCodeWrong = "This code is not right. Wait for the next code in your app, or use a recovery code.";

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
            return new AuthFieldsWrong(new(Email: email.Length == 0 ? EmailMissing : null, Password: password.Length == 0 ? PasswordMissing : null));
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
        var wrong = new AuthFieldErrors(
            Name: name.Trim().Length == 0 ? NameMissing : null,
            Email: email.Length == 0 ? EmailMissing : email.Contains('@', StringComparison.Ordinal) ? null : EmailIncomplete,
            Password: NewPasswordError(password));
        if (wrong.Any)
        {
            return new AuthFieldsWrong(wrong);
        }

        return await client.Auth.RegisterAsync(email, password, name, cancellationToken) switch
        {
            AuthResponse registered => new AuthSignedIn(registered.Token, next),
            ApiFailure { StatusCode: StatusCodes.Status409Conflict } failure => new AuthFailed(DashboardErrorMapper.Map(failure) with
            {
                Title = "Email already registered",
                Message = "Sign in with this address or use a different email to create an account.",
            }),
            ApiFailure failure when failure is ValidationFailed invalid && RejectedField(invalid.Message) is { Any: true } fields => new AuthFieldsWrong(fields),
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

    public static async ValueTask<AuthEmailOutcome> ForgotPasswordAsync(
        TerraScaleClient client,
        string email,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(email);
        if (email.Length == 0)
        {
            return new AuthFieldsWrong(new(Email: EmailMissing));
        }

        return await client.Auth.ForgotPasswordAsync(email, cancellationToken) switch
        {
            ForgotPasswordResponse => new AuthEmailRequested(),
            ApiFailure failure => new AuthFailed(DashboardErrorMapper.Map(failure)),
        };
    }

    public static async ValueTask<AuthEmailOutcome> RequestLoginCodeAsync(
        TerraScaleClient client,
        string email,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(email);
        if (email.Length == 0)
        {
            return new AuthFieldsWrong(new(Email: EmailMissing));
        }

        return await client.Auth.RequestLoginCodeAsync(email, cancellationToken) switch
        {
            LoginCodeRequestedResponse => new AuthEmailRequested(),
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
            return new AuthFieldsWrong(new(Email: EmailMissing));
        }

        if (code.Length == 0)
        {
            return new AuthFieldsWrong(new(Code: CodeMissing));
        }

        return await client.Auth.VerifyLoginCodeAsync(email, code, cancellationToken) switch
        {
            AuthResponse signedIn => new AuthSignedIn(signedIn.Token, next),
            MfaChallengeRequired challenge => new AuthMfaRequired(challenge.ChallengeToken, next),
            ApiFailure failure when failure is ValidationFailed => new AuthFieldsWrong(new(Code: CodeWrong)),
            ApiFailure failure => new AuthFailed(DashboardErrorMapper.Map(failure)),
        };
    }

    public static async ValueTask<AuthEmailOutcome> RequestMagicLinkAsync(
        TerraScaleClient client,
        string email,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(email);
        if (email.Length == 0)
        {
            return new AuthFieldsWrong(new(Email: EmailMissing));
        }

        return await client.Auth.RequestMagicLinkAsync(email, cancellationToken) switch
        {
            MagicLinkRequestedResponse => new AuthEmailRequested(),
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

        var tooShort = NewPasswordError(password);
        var wrong = new AuthFieldErrors(
            Password: tooShort,
            Confirm: tooShort is null && !string.Equals(password, confirm, StringComparison.Ordinal) ? "The two passwords are not the same." : null);
        if (wrong.Any)
        {
            return new AuthFieldsWrong(wrong);
        }

        return await client.Auth.ResetPasswordAsync(token, password, cancellationToken) switch
        {
            PasswordResetResponse => new PasswordResetDone(),
            ApiFailure failure when failure is ValidationFailed { Code: ApiErrorCodes.ValidationError } => new AuthFieldsWrong(new(Password: PasswordEasy)),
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
            return new AuthFieldsWrong(new(Code: MfaCodeMissing));
        }

        return await client.Auth.CompleteMfaChallengeAsync(challengeToken, code, cancellationToken) switch
        {
            AuthResponse signedIn => new AuthSignedIn(signedIn.Token, next),
            ApiFailure failure when failure is Unauthorized { Code: ApiErrorCodes.InvalidMfaChallenge } => new MfaChallengeExpired(),
            ApiFailure { Code: ApiErrorCodes.InvalidMfaCode } => new AuthFieldsWrong(new(Code: MfaCodeWrong)),
            ApiFailure failure => new AuthFailed(DashboardErrorMapper.Map(failure)),
        };
    }

    private static string? NewPasswordError(string password) => password.Length switch
    {
        0 => "Choose a password.",
        < PasswordPolicy.MinLength => $"Use at least {PasswordPolicy.MinLength} characters.",
        > PasswordPolicy.MaxLength => $"Use at most {PasswordPolicy.MaxLength} characters.",
        _ => null,
    };

    private static AuthFieldErrors RejectedField(string message) =>
        message.StartsWith("Password", StringComparison.Ordinal) ? new(Password: PasswordEasy)
        : message.Contains("email address", StringComparison.OrdinalIgnoreCase) ? new(Email: EmailIncomplete)
        : message.StartsWith("Name", StringComparison.Ordinal) ? new(Name: message)
        : AuthFieldErrors.None;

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
                "Part of the link is missing. Open the app and sign in there again.",
                StatusCodes.Status400BadRequest);
        }

        return await bridge.LookupAsync(user.Id, user.Token, requestToken, cancellationToken) switch
        {
            OAuthConsentView view => new ConsentPrompt(new ConsentPageModel(user, view)),
            OAuthConsentRejected => new ConsentFailed("This request has ended or was already answered. Open the app and sign in there again.", StatusCodes.Status400BadRequest),
        };
    }
}
