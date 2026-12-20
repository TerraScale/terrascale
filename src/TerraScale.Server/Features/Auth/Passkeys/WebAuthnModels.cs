using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth.Passkeys;

public sealed record PasskeyDescriptor(string Id, string Type, IReadOnlyList<string>? Transports = null);

public sealed record PasskeyLoginOptionsRequest(string? Email = null);

public sealed record PasskeyLoginOptionsResponse(
    string ChallengeId,
    string Challenge,
    string RpId,
    int TimeoutMs,
    string UserVerification,
    IReadOnlyList<PasskeyDescriptor> AllowCredentials);

public sealed record PasskeyLoginVerifyRequest(
    string ChallengeId,
    string CredentialId,
    string ClientDataJson,
    string AuthenticatorData,
    string Signature,
    string? UserHandle = null);

public sealed record PasskeyInfo(string Id, string Name, DateTimeOffset CreatedAt, DateTimeOffset? LastUsedAt);

public sealed record PasskeyListResponse(IReadOnlyList<PasskeyInfo> Items);

public sealed record PasskeyRpInfo(string Id, string Name);

public sealed record PasskeyUserEntity(string Id, string Name, string DisplayName);

public sealed record PasskeyCredParam(string Type, int Alg);

public sealed record PasskeyRegisterOptionsResponse(
    string ChallengeId,
    string Challenge,
    PasskeyRpInfo Rp,
    PasskeyUserEntity User,
    IReadOnlyList<PasskeyCredParam> PubKeyCredParams,
    IReadOnlyList<PasskeyDescriptor> ExcludeCredentials,
    int TimeoutMs,
    string Attestation);

public sealed record PasskeyRegisterVerifyRequest(
    string ChallengeId,
    string? Name,
    string CredentialId,
    string ClientDataJson,
    string AttestationObject,
    IReadOnlyList<string>? Transports = null,
    string? Password = null,
    string? Code = null);

public sealed record RenamePasskeyRequest(string Name);

public sealed record PasskeyDeletedResponse(bool Deleted);

public readonly record struct PasskeyInvalid(string Reason);

public readonly record struct PasskeyNotFound(string Id);

public readonly record struct PasskeyLoginVerified(UserInfo User, bool UserVerified);

public readonly union PasskeyRegisterOptionsOutcome(PasskeyRegisterOptionsResponse, SystemConflict, SystemStorageError);

public readonly union PasskeyLoginOptionsOutcome(PasskeyLoginOptionsResponse, SystemStorageError);

public readonly union PasskeyRegisterOutcome(PasskeyInfo, PasskeyInvalid, SystemConflict, SystemStorageError);

public readonly union PasskeyLoginOutcome(PasskeyLoginVerified, PasskeyInvalid, SystemStorageError);

public readonly union PasskeyListOutcome(IReadOnlyList<PasskeyInfo>, SystemStorageError);

public readonly union PasskeyRenameOutcome(PasskeyInfo, SystemValidation, PasskeyNotFound, SystemStorageError);

public readonly union PasskeyDeleteOutcome(bool, PasskeyNotFound, SystemStorageError);

public readonly union PasskeyChallengeCheckOutcome(bool, SystemStorageError);
