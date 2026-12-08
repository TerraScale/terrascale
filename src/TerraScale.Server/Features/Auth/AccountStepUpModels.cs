using TerraScale.Server.Features.Auth.Mfa;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed record AccountStepUpRequest(string? Password = null, string? Code = null);

public sealed record AccountStepUpRequirements(bool PasswordRequired, bool CodeRequired, bool SignInRequired, DateTimeOffset? RecentSignInUntil);

public readonly record struct StepUpPassed(string UserId);

public readonly record struct StepUpPasswordRequired;

public readonly record struct StepUpPasswordWrong(string Message);

public readonly record struct StepUpCodeRequired;

public readonly record struct StepUpCodeWrong(string Reason);

public readonly record struct StepUpSignInRequired;

public readonly union StepUpOutcome(
    StepUpPassed,
    StepUpPasswordRequired,
    StepUpPasswordWrong,
    StepUpCodeRequired,
    StepUpCodeWrong,
    StepUpSignInRequired,
    AccountLocked,
    MfaLocked,
    AuthThrottled,
    AuthBusy,
    UserNotFound,
    SystemStorageError);

public readonly union StepUpRequirementsOutcome(AccountStepUpRequirements, UserNotFound, SystemStorageError);

public readonly record struct SessionSignedIn(DateTimeOffset At);

public readonly record struct SessionSignInUnknown;

public readonly union SessionSignInOutcome(SessionSignedIn, SessionSignInUnknown, SystemStorageError);

public readonly union DeletedAccountEraseOutcome(bool, SystemStorageError);
