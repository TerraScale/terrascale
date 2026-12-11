using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth.Mfa;

public sealed record MfaStatusResponse(bool Enabled, int RecoveryCodesRemaining, DateTimeOffset? EnabledAt);

public sealed record MfaSetupResponse(string Secret, string OtpauthUri, IReadOnlyList<string> RecoveryCodes);

public sealed record MfaCodeRequest(string? Code);

public sealed record MfaConfirmResponse(bool Enabled, int RecoveryCodesRemaining);

public sealed record MfaDisableRequest(string? Password, string? Code);

public sealed record MfaDisabledResponse(bool Enabled);

public sealed record MfaRecoveryCodesResponse(IReadOnlyList<string> RecoveryCodes);

public sealed record MfaChallengeRequest(string? ChallengeToken, string? Code);

public sealed record MfaRequiredResponse(bool MfaRequired, string ChallengeToken);

public readonly record struct MfaAlreadyEnabled(string UserId);

public readonly record struct MfaConflict(string Reason);

public readonly record struct MfaNotPending(string UserId);

public readonly record struct MfaNotEnabled(string UserId);

public readonly record struct MfaCodeRejected(string Reason);

public readonly record struct MfaLocked(string UserId, DateTimeOffset RetryAt);

public readonly record struct MfaBusy(TimeSpan RetryAfter);

public readonly record struct MfaVerified(string UserId, bool UsedRecoveryCode, string Factor);

public readonly record struct IssuedMfaChallenge(string ChallengeToken, DateTimeOffset ExpiresAt);

public readonly record struct MfaChallengeGrant(string ChallengeId, string UserId, DateTimeOffset UpdatedAt, long FailedAttempts);

public readonly record struct MfaChallengeInvalid(string Reason);

public readonly record struct MfaChallengeConsumed(string UserId);

public readonly union MfaEnabledOutcome(bool, SystemStorageError);

public readonly union MfaStatusOutcome(MfaStatusResponse, SystemStorageError);

public readonly union MfaSetupOutcome(MfaSetupResponse, MfaAlreadyEnabled, MfaConflict, SystemStorageError);

public readonly union MfaConfirmOutcome(MfaConfirmResponse, MfaCodeRejected, MfaNotPending, MfaAlreadyEnabled, MfaBusy, SystemStorageError);

public readonly union MfaVerifyOutcome(MfaVerified, MfaCodeRejected, MfaNotEnabled, MfaLocked, MfaBusy, SystemStorageError);

public readonly union MfaDisableOutcome(MfaDisabledResponse, SystemStorageError);

public readonly union MfaRegenerateOutcome(MfaRecoveryCodesResponse, MfaNotEnabled, MfaConflict, SystemStorageError);

public readonly union MfaChallengeCreateOutcome(IssuedMfaChallenge, SystemStorageError);

public readonly union MfaChallengeLookupOutcome(MfaChallengeGrant, MfaChallengeInvalid, MfaLocked, SystemStorageError);

public readonly union MfaChallengeConsumeOutcome(MfaChallengeConsumed, MfaChallengeInvalid, SystemStorageError);

public readonly union MfaPruneOutcome(int, SystemStorageError);
