using System.Text.Json;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.UserPools;

public readonly record struct PoolError(int Status, string Code, string Message, TimeSpan? RetryAfter = null);

public readonly record struct PoolDone;

public readonly union PoolResult<T>(T, PoolError)
    where T : notnull;

public sealed record PoolPasskeySettings(string RpId, string RpName, IReadOnlyList<string> Origins);

public sealed record PoolSettings
{
    public string? DisplayName { get; init; }
    public bool SignUpEnabled { get; init; } = true;
    public bool RequireVerifiedEmail { get; init; }
    public bool EmailSignInEnabled { get; init; }
    public int MinPasswordLength { get; init; } = 10;
    public int AccessTokenSeconds { get; init; } = 300;
    public int SessionIdleSeconds { get; init; } = 30 * 86400;
    public int SessionMaxSeconds { get; init; } = 90 * 86400;
    public int MaxSessionsPerUser { get; init; } = 20;
    public PoolPasskeySettings? Passkeys { get; init; }
    public IReadOnlyList<string> RedirectUris { get; init; } = [];
}

public sealed record PoolProviderInput(string ClientId, string ClientSecret)
{
    public override string ToString() => nameof(PoolProviderInput);
}

public sealed record PoolSettingsInput(
    string? DisplayName = null,
    bool? SignUpEnabled = null,
    bool? RequireVerifiedEmail = null,
    int? MinPasswordLength = null,
    int? AccessTokenSeconds = null,
    int? SessionIdleSeconds = null,
    int? SessionMaxSeconds = null,
    int? MaxSessionsPerUser = null,
    PoolPasskeySettings? Passkeys = null,
    IReadOnlyList<string>? RedirectUris = null,
    IReadOnlyDictionary<string, PoolProviderInput?>? Providers = null,
    bool? EmailSignInEnabled = null);

public sealed record UserPoolInfo(
    string Name,
    string ProjectId,
    string Issuer,
    IReadOnlyList<string> Regions,
    DateTimeOffset CreatedAt,
    PoolSettings? Settings = null,
    IReadOnlyDictionary<string, string>? Providers = null);

public sealed record UserPoolList(IReadOnlyList<UserPoolInfo> Items);

public sealed record PoolClient(string? Ip = null, string? UserAgent = null);

public sealed record PoolUser(
    string Id,
    string? Email,
    bool EmailVerified,
    string? Username,
    string? Name,
    JsonElement? Metadata,
    bool Disabled,
    bool HasPassword,
    bool MfaEnabled,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? DisabledAt,
    DateTimeOffset? LastSignInAt,
    string? PendingEmail = null,
    int? RecoveryCodesLeft = null)
{
    public override string ToString() => nameof(PoolUser);
}

public sealed record PoolUserList(IReadOnlyList<PoolUser> Items, string? NextCursor);

public sealed record CreatePoolUserRequest(
    string? Id = null,
    string? Email = null,
    bool EmailVerified = false,
    string? Username = null,
    string? Name = null,
    string? Password = null,
    JsonElement? Metadata = null)
{
    public override string ToString() => nameof(CreatePoolUserRequest);
}

public sealed record UpdatePoolUserRequest(
    string? Email = null,
    bool? EmailVerified = null,
    string? Username = null,
    string? Name = null,
    string? Password = null,
    JsonElement? Metadata = null)
{
    public override string ToString() => nameof(UpdatePoolUserRequest);
}

public sealed record PoolUserDeleted(string Id, bool Deleted);

public sealed record PoolSessionInfo(
    string Id,
    string UserId,
    DateTimeOffset AuthenticatedAt,
    DateTimeOffset LastUsedAt,
    DateTimeOffset ExpiresAt,
    IReadOnlyList<string> Methods,
    PoolClient? Client);

public sealed record PoolSessionList(IReadOnlyList<PoolSessionInfo> Items);

public sealed record PoolRevoked(int Sessions);

public sealed record PoolSessionTokens(
    string SessionId,
    string AccessToken,
    DateTimeOffset AccessTokenExpiresAt,
    string RefreshToken,
    DateTimeOffset RefreshTokenExpiresAt)
{
    public override string ToString() => nameof(PoolSessionTokens);
}

public sealed record PoolMfaChallenge(string Token, DateTimeOffset ExpiresAt, IReadOnlyList<string> Methods)
{
    public override string ToString() => nameof(PoolMfaChallenge);
}

public sealed record PoolDelivery(string To, string UserId, string Token, DateTimeOffset ExpiresAt)
{
    public override string ToString() => nameof(PoolDelivery);
}

public sealed record PoolDeliveryResponse(PoolDelivery? Delivery);

public sealed record PoolSignInResponse(
    string Status,
    PoolUser? User = null,
    PoolSessionTokens? Session = null,
    PoolMfaChallenge? Challenge = null,
    bool Created = false)
{
    public const string SignedIn = "signed_in";
    public const string MfaRequired = "mfa_required";
}

public sealed record PoolSignUpResponse(PoolUser User, PoolDelivery? Verification, PoolSessionTokens? Session);

public sealed record PoolSignUpRequest(
    string? Email = null,
    string? Username = null,
    string? Password = null,
    string? Name = null,
    JsonElement? Metadata = null,
    PoolClient? Client = null)
{
    public override string ToString() => nameof(PoolSignUpRequest);
}

public sealed record PoolSignInRequest(string Identifier, string Password, PoolClient? Client = null)
{
    public override string ToString() => nameof(PoolSignInRequest);
}

public sealed record PoolMfaSignInRequest(string ChallengeToken, string Code, PoolClient? Client = null)
{
    public override string ToString() => nameof(PoolMfaSignInRequest);
}

public sealed record PoolRefreshRequest(string RefreshToken, PoolClient? Client = null)
{
    public override string ToString() => nameof(PoolRefreshRequest);
}

public sealed record PoolSignOutRequest(string RefreshToken)
{
    public override string ToString() => nameof(PoolSignOutRequest);
}

public sealed record PoolAccessRequest(string AccessToken)
{
    public override string ToString() => nameof(PoolAccessRequest);
}

public sealed record PoolVerifiedSession(PoolUser User, PoolSessionInfo Session);

public sealed record PoolChangePasswordRequest(string AccessToken, string NewPassword, string? CurrentPassword = null)
{
    public override string ToString() => nameof(PoolChangePasswordRequest);
}

public sealed record PoolIdentifierRequest(string Identifier, PoolClient? Client = null)
{
    public override string ToString() => nameof(PoolIdentifierRequest);
}

public sealed record PoolResetPasswordRequest(string Token, string NewPassword, PoolClient? Client = null)
{
    public override string ToString() => nameof(PoolResetPasswordRequest);
}

public sealed record PoolVerifyEmailRequest(string Token, string? AccessToken = null, string? Password = null)
{
    public override string ToString() => nameof(PoolVerifyEmailRequest);
}

public sealed record PoolCodeRequest(string AccessToken, string Code)
{
    public override string ToString() => nameof(PoolCodeRequest);
}

public sealed record PoolTotpSetup(string Secret, string Uri)
{
    public override string ToString() => nameof(PoolTotpSetup);
}

public sealed record PoolRecoveryCodes(IReadOnlyList<string> RecoveryCodes)
{
    public override string ToString() => nameof(PoolRecoveryCodes);
}

public sealed record PoolPasskey(string Id, string Name, DateTimeOffset CreatedAt, DateTimeOffset? LastUsedAt, string? RpId = null);

public sealed record PoolPasskeyList(IReadOnlyList<PoolPasskey> Items);

public sealed record PoolPasskeyStart(string ChallengeToken, JsonElement PublicKey, DateTimeOffset ExpiresAt)
{
    public override string ToString() => nameof(PoolPasskeyStart);
}

public sealed record PoolPasskeyRegisterRequest(
    string AccessToken, string ChallengeToken, string CredentialId, string ClientDataJson, string AttestationObject, string? Name = null)
{
    public override string ToString() => nameof(PoolPasskeyRegisterRequest);
}

public sealed record PoolPasskeySignInRequest(
    string ChallengeToken, string CredentialId, string ClientDataJson, string AuthenticatorData, string Signature, PoolClient? Client = null)
{
    public override string ToString() => nameof(PoolPasskeySignInRequest);
}

public sealed record PoolSocialStartRequest(string RedirectUri, PoolClient? Client = null);

public sealed record PoolStartRequest(PoolClient? Client = null, string? RpId = null);

public sealed record PoolPasskeyStartRequest(string AccessToken, string? RpId = null)
{
    public override string ToString() => nameof(PoolPasskeyStartRequest);
}

public sealed record PoolSocialStart(string AuthorizationUrl, string State, DateTimeOffset ExpiresAt)
{
    public override string ToString() => nameof(PoolSocialStart);
}

public sealed record PoolSocialFinishRequest(string State, string Code, PoolClient? Client = null)
{
    public override string ToString() => nameof(PoolSocialFinishRequest);
}

public sealed record PoolTenantLink(string TenantId, string? Role, DateTimeOffset LinkedAt);

public sealed record PoolTenantLinkList(IReadOnlyList<PoolTenantLink> Items);

public sealed record PoolTenantLinkRequest(string? Role = null);

public sealed record PoolRevocation(long Sequence, string SessionId, string UserId, string Reason, DateTimeOffset RevokedAt);

public sealed record PoolRevocationList(IReadOnlyList<PoolRevocation> Items, long Cursor, bool Reset);

public sealed record PoolEvent(string Id, string Type, string? UserId, string? SessionId, string? Ip, string? Detail, DateTimeOffset At);

public sealed record PoolEventList(IReadOnlyList<PoolEvent> Items, string? NextCursor);

public sealed record PoolJwks(IReadOnlyList<IReadOnlyDictionary<string, string>> Keys);

public sealed record PoolImportPasskey(string CredentialId, string PublicKeyCose, long SignCount = 0, string? Name = null, DateTimeOffset? CreatedAt = null, string? RpId = null);

public sealed record PoolImportIdentity(string Provider, string Subject);

public sealed record PoolImportUser(
    string? Id = null,
    string? Email = null,
    bool EmailVerified = false,
    string? Username = null,
    string? Name = null,
    JsonElement? Metadata = null,
    string? PasswordHash = null,
    bool Disabled = false,
    string? TotpSecret = null,
    IReadOnlyList<string>? RecoveryCodeHashes = null,
    IReadOnlyList<PoolImportPasskey>? Passkeys = null,
    IReadOnlyList<PoolImportIdentity>? Identities = null,
    DateTimeOffset? CreatedAt = null)
{
    public override string ToString() => nameof(PoolImportUser);
}

public sealed record PoolImportRequest(IReadOnlyList<PoolImportUser> Users, bool UpdateExisting = false, bool ReplaceUnverified = false);

public sealed record PoolImportRow(int Index, string Status, string? Id = null, string? Code = null, string? Message = null);

public sealed record PoolImportResponse(int Created, int Updated, int Unchanged, int Failed, IReadOnlyList<PoolImportRow> Rows);

public sealed record PoolExportResponse(IReadOnlyList<PoolImportUser> Users, string? NextCursor);

public sealed record PoolPasskeyDomainRequest(string RpName, IReadOnlyList<string> Origins);

public sealed record PoolPasskeyDomainList(IReadOnlyList<PoolPasskeySettings> Items, string? NextCursor);

public sealed record PoolEmailSignInRequest(string Identifier, bool SignUp = false, PoolClient? Client = null)
{
    public override string ToString() => nameof(PoolEmailSignInRequest);
}

public sealed record PoolEmailSignInDelivery(string To, string? UserId, string Token, string Code, DateTimeOffset ExpiresAt)
{
    public override string ToString() => nameof(PoolEmailSignInDelivery);
}

public sealed record PoolEmailSignInStart(string ChallengeToken, DateTimeOffset ExpiresAt, PoolEmailSignInDelivery? Delivery)
{
    public override string ToString() => nameof(PoolEmailSignInStart);
}

public sealed record PoolEmailSignInFinishRequest(string? Token = null, string? ChallengeToken = null, string? Code = null, PoolClient? Client = null)
{
    public override string ToString() => nameof(PoolEmailSignInFinishRequest);
}

public sealed record PoolEndSessionRequest(string AccessToken, string SessionId)
{
    public override string ToString() => nameof(PoolEndSessionRequest);
}

public sealed record PoolSignOutEverywhereRequest(string AccessToken, bool KeepCurrent = false)
{
    public override string ToString() => nameof(PoolSignOutEverywhereRequest);
}

public sealed record PoolUpdateAccountRequest(string AccessToken, string? Name = null)
{
    public override string ToString() => nameof(PoolUpdateAccountRequest);
}

public sealed record PoolDeletePasskeyRequest(string AccessToken, string PasskeyId)
{
    public override string ToString() => nameof(PoolDeletePasskeyRequest);
}

public sealed record PoolAccountExportRequest(string AccessToken, string? EventsCursor = null)
{
    public override string ToString() => nameof(PoolAccountExportRequest);
}

public sealed record PoolAccountExport(
    PoolUser User,
    IReadOnlyList<PoolSessionInfo> Sessions,
    IReadOnlyList<PoolPasskey> Passkeys,
    IReadOnlyList<PoolImportIdentity> Identities,
    IReadOnlyList<PoolTenantLink> Tenants,
    IReadOnlyList<PoolEvent> Events,
    string? NextEventsCursor)
{
    public override string ToString() => nameof(PoolAccountExport);
}
