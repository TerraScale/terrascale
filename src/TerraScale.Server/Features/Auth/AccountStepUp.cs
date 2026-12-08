using TerraScale.Server.Features.Auth.Mfa;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class AccountStepUp(SystemStore systemStore, MfaStore mfaStore, AuthLedger ledger, TimeProvider timeProvider)
{
    public static readonly TimeSpan RecentSignIn = TimeSpan.FromMinutes(10);

    public async ValueTask<StepUpRequirementsOutcome> RequirementsAsync(string userId, string? sessionToken, CancellationToken cancellationToken)
    {
        var password = await systemStore.HasPasswordAsync(userId, cancellationToken);
        return password switch
        {
            bool hasPassword => await WithMfaAsync(userId, sessionToken, hasPassword, cancellationToken),
            UserNotFound missing => missing,
            SystemStorageError s => s,
        };
    }

    public async ValueTask<StepUpOutcome> VerifyAsync(string userId, string? sessionToken, AccountStepUpRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var required = await RequirementsAsync(userId, sessionToken, cancellationToken);
        return required switch
        {
            AccountStepUpRequirements requirements => await CheckAsync(userId, requirements, request, cancellationToken),
            UserNotFound missing => missing,
            SystemStorageError s => s,
        };
    }

    private async ValueTask<StepUpRequirementsOutcome> WithMfaAsync(string userId, string? sessionToken, bool hasPassword, CancellationToken cancellationToken)
    {
        var mfa = await mfaStore.IsEnabledAsync(userId, cancellationToken);
        return mfa switch
        {
            bool codeRequired when hasPassword => new AccountStepUpRequirements(true, codeRequired, false, null),
            bool codeRequired => await WithRecentSignInAsync(userId, sessionToken, codeRequired, cancellationToken),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<StepUpRequirementsOutcome> WithRecentSignInAsync(string userId, string? sessionToken, bool codeRequired, CancellationToken cancellationToken)
    {
        var signedIn = await systemStore.SessionSignedInAtAsync(userId, sessionToken, cancellationToken);
        return signedIn switch
        {
            SessionSignedIn at => new AccountStepUpRequirements(false, codeRequired, at.At + RecentSignIn <= timeProvider.GetUtcNow(), at.At + RecentSignIn),
            SessionSignInUnknown => new AccountStepUpRequirements(false, codeRequired, true, null),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<StepUpOutcome> CheckAsync(string userId, AccountStepUpRequirements required, AccountStepUpRequest request, CancellationToken cancellationToken)
    {
        if (required.SignInRequired)
        {
            return new StepUpSignInRequired();
        }

        if (required.PasswordRequired && request.Password is not { Length: > 0 })
        {
            return new StepUpPasswordRequired();
        }

        if (required.CodeRequired && string.IsNullOrWhiteSpace(request.Code))
        {
            return new StepUpCodeRequired();
        }

        return required.PasswordRequired
            ? await CheckPasswordAsync(userId, required, request, cancellationToken)
            : await CheckCodeAsync(userId, required, request.Code, cancellationToken);
    }

    private async ValueTask<StepUpOutcome> CheckPasswordAsync(string userId, AccountStepUpRequirements required, AccountStepUpRequest request, CancellationToken cancellationToken)
    {
        var checkedPassword = await systemStore.CheckPasswordAsync(userId, request.Password, cancellationToken);
        return checkedPassword switch
        {
            PasswordAccepted => await CheckCodeAsync(userId, required, request.Code, cancellationToken),
            PasswordNotSet => new StepUpSignInRequired(),
            WrongPassword wrong => new StepUpPasswordWrong(wrong.Message),
            AccountLocked locked => locked,
            AuthThrottled throttled => throttled,
            AuthBusy busy => busy,
            UserNotFound missing => missing,
            SystemStorageError s => s,
        };
    }

    private async ValueTask<StepUpOutcome> CheckCodeAsync(string userId, AccountStepUpRequirements required, string? code, CancellationToken cancellationToken)
    {
        if (!required.CodeRequired)
        {
            return new StepUpPassed(userId);
        }

        var verified = await mfaStore.VerifyCodeAsync(userId, code, cancellationToken);
        return verified switch
        {
            MfaVerified factor => await ConsumeAsync(factor, cancellationToken),
            MfaNotEnabled => new StepUpPassed(userId),
            MfaCodeRejected rejected => new StepUpCodeWrong(rejected.Reason),
            MfaLocked locked => locked,
            MfaBusy busy => new AuthThrottled(busy.RetryAfter),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<StepUpOutcome> ConsumeAsync(MfaVerified factor, CancellationToken cancellationToken)
    {
        var reuse = await ledger.RecordAndCheckAsync([mfaStore.FactorRedemption(factor, string.Empty)], cancellationToken);
        return reuse switch
        {
            SingleRedemption => new StepUpPassed(factor.UserId),
            ReuseDetected => new StepUpCodeWrong("The code was already used; every sign-in made with it was revoked."),
            SystemStorageError s => s,
        };
    }
}
