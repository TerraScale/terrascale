using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TerraScale;

public sealed record UserPoolPasskeySettings(
    string RpId,
    string RpName,
    IReadOnlyList<string> Origins);

public sealed record UserPoolSettings(
    bool SignUpEnabled,
    bool RequireVerifiedEmail,
    bool EmailSignInEnabled,
    int MinPasswordLength,
    int AccessTokenSeconds,
    int SessionIdleSeconds,
    int SessionMaxSeconds,
    int MaxSessionsPerUser,
    IReadOnlyList<string> RedirectUris,
    string? DisplayName = null,
    UserPoolPasskeySettings? Passkeys = null);

public sealed record UserPoolProvider(
    string ClientId,
    string ClientSecret)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder, (nameof(ClientId), ClientId), (nameof(ClientSecret), SdkRedaction.Secret(ClientSecret)));
}

public sealed record SaveUserPoolOptions(
    [property: JsonIgnore] IReadOnlyList<string>? Regions = null,
    string? DisplayName = null,
    bool? SignUpEnabled = null,
    bool? RequireVerifiedEmail = null,
    bool? EmailSignInEnabled = null,
    int? MinPasswordLength = null,
    int? AccessTokenSeconds = null,
    int? SessionIdleSeconds = null,
    int? SessionMaxSeconds = null,
    int? MaxSessionsPerUser = null,
    UserPoolPasskeySettings? Passkeys = null,
    IReadOnlyList<string>? RedirectUris = null,
    IReadOnlyDictionary<string, UserPoolProvider?>? Providers = null);

public sealed record UserPoolInfo(
    string Name,
    string ProjectId,
    string Issuer,
    IReadOnlyList<string> Regions,
    DateTimeOffset CreatedAt,
    UserPoolSettings? Settings = null,
    IReadOnlyDictionary<string, string>? Providers = null);

public sealed record PoolClientInfo(
    string? Ip = null,
    string? UserAgent = null);

public sealed record UserPoolUser(
    string Id,
    bool EmailVerified,
    bool Disabled,
    bool HasPassword,
    bool MfaEnabled,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? Email = null,
    string? Username = null,
    string? Name = null,
    JsonElement? Metadata = null,
    DateTimeOffset? DisabledAt = null,
    DateTimeOffset? LastSignInAt = null,
    string? PendingEmail = null,
    int? RecoveryCodesLeft = null);

public sealed record PoolUserPage(
    IReadOnlyList<UserPoolUser> Items,
    string? NextCursor = null);

public sealed record CreatePoolUser(
    string? Id = null,
    string? Email = null,
    bool EmailVerified = false,
    string? Username = null,
    string? Name = null,
    string? Password = null,
    JsonElement? Metadata = null)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder, (nameof(Id), Id), (nameof(Email), Email), (nameof(EmailVerified), EmailVerified), (nameof(Username), Username), (nameof(Name), Name), (nameof(Password), SdkRedaction.Secret(Password)), (nameof(Metadata), Metadata));
}

public sealed record UpdatePoolUser(
    string? Email = null,
    bool? EmailVerified = null,
    string? Username = null,
    string? Name = null,
    string? Password = null,
    JsonElement? Metadata = null)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder, (nameof(Email), Email), (nameof(EmailVerified), EmailVerified), (nameof(Username), Username), (nameof(Name), Name), (nameof(Password), SdkRedaction.Secret(Password)), (nameof(Metadata), Metadata));
}

public sealed record PoolSession(
    string Id,
    string UserId,
    DateTimeOffset AuthenticatedAt,
    DateTimeOffset LastUsedAt,
    DateTimeOffset ExpiresAt,
    IReadOnlyList<string> Methods,
    PoolClientInfo? Client = null);

public sealed record PoolSessionTokens(
    string SessionId,
    string AccessToken,
    DateTimeOffset AccessTokenExpiresAt,
    string RefreshToken,
    DateTimeOffset RefreshTokenExpiresAt)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder, (nameof(SessionId), SessionId), (nameof(AccessToken), SdkRedaction.Secret(AccessToken)), (nameof(AccessTokenExpiresAt), AccessTokenExpiresAt), (nameof(RefreshToken), SdkRedaction.Secret(RefreshToken)), (nameof(RefreshTokenExpiresAt), RefreshTokenExpiresAt));
}

public sealed record PoolMfaChallenge(
    string Token,
    DateTimeOffset ExpiresAt,
    IReadOnlyList<string> Methods)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder, (nameof(Token), SdkRedaction.Secret(Token)), (nameof(ExpiresAt), ExpiresAt), (nameof(Methods), Methods));
}

public sealed record PoolSignInResult(
    string Status,
    bool Created,
    UserPoolUser? User = null,
    PoolSessionTokens? Session = null,
    PoolMfaChallenge? Challenge = null);

public sealed record PoolDelivery(
    string To,
    string UserId,
    string Token,
    DateTimeOffset ExpiresAt)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder, (nameof(To), To), (nameof(UserId), UserId), (nameof(Token), SdkRedaction.Secret(Token)), (nameof(ExpiresAt), ExpiresAt));
}

public sealed record PoolSignUp(
    string Password,
    string? Email = null,
    string? Username = null,
    string? Name = null,
    JsonElement? Metadata = null,
    PoolClientInfo? Client = null)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder, (nameof(Password), SdkRedaction.Secret(Password)), (nameof(Email), Email), (nameof(Username), Username), (nameof(Name), Name), (nameof(Metadata), Metadata), (nameof(Client), Client));
}

public sealed record PoolSignUpResult(
    UserPoolUser User,
    PoolDelivery? Verification = null,
    PoolSessionTokens? Session = null);

public sealed record PoolSignIn(
    string Identifier,
    string Password,
    PoolClientInfo? Client = null)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder, (nameof(Identifier), Identifier), (nameof(Password), SdkRedaction.Secret(Password)), (nameof(Client), Client));
}

public sealed record PoolMfaSignIn(
    string ChallengeToken,
    string Code,
    PoolClientInfo? Client = null)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder, (nameof(ChallengeToken), SdkRedaction.Secret(ChallengeToken)), (nameof(Code), SdkRedaction.Secret(Code)), (nameof(Client), Client));
}

public sealed record PoolVerifiedSession(
    UserPoolUser User,
    PoolSession Session);

public sealed record PoolPasswordChange(
    string AccessToken,
    string NewPassword,
    string? CurrentPassword = null)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder, (nameof(AccessToken), SdkRedaction.Secret(AccessToken)), (nameof(NewPassword), SdkRedaction.Secret(NewPassword)), (nameof(CurrentPassword), SdkRedaction.Secret(CurrentPassword)));
}

public sealed record PoolPasswordReset(
    string Token,
    string NewPassword,
    PoolClientInfo? Client = null)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder, (nameof(Token), SdkRedaction.Secret(Token)), (nameof(NewPassword), SdkRedaction.Secret(NewPassword)), (nameof(Client), Client));
}

public sealed record PoolEmailVerification(
    string Token,
    string? AccessToken = null,
    string? Password = null)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder, (nameof(Token), SdkRedaction.Secret(Token)), (nameof(AccessToken), SdkRedaction.Secret(AccessToken)), (nameof(Password), SdkRedaction.Secret(Password)));
}

public sealed record PoolTotpSetup(
    string Secret,
    string Uri)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder, (nameof(Secret), SdkRedaction.Secret(Secret)), (nameof(Uri), SdkRedaction.Secret(Uri)));
}

public sealed record PoolPasskey(
    string Id,
    string Name,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastUsedAt = null,
    string? RpId = null);

public sealed record PoolPasskeyCeremony(
    string ChallengeToken,
    JsonElement PublicKey,
    DateTimeOffset ExpiresAt)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder, (nameof(ChallengeToken), SdkRedaction.Secret(ChallengeToken)), (nameof(PublicKey), SdkRedaction.Secret(PublicKey.ToString())), (nameof(ExpiresAt), ExpiresAt));
}

public sealed record PoolPasskeyRegistration(
    string AccessToken,
    string ChallengeToken,
    string CredentialId,
    string ClientDataJson,
    string AttestationObject,
    string? Name = null)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder, (nameof(AccessToken), SdkRedaction.Secret(AccessToken)), (nameof(ChallengeToken), SdkRedaction.Secret(ChallengeToken)), (nameof(CredentialId), CredentialId), (nameof(ClientDataJson), ClientDataJson), (nameof(AttestationObject), AttestationObject), (nameof(Name), Name));
}

public sealed record PoolPasskeyAssertion(
    string ChallengeToken,
    string CredentialId,
    string ClientDataJson,
    string AuthenticatorData,
    string Signature,
    PoolClientInfo? Client = null)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder, (nameof(ChallengeToken), SdkRedaction.Secret(ChallengeToken)), (nameof(CredentialId), CredentialId), (nameof(ClientDataJson), ClientDataJson), (nameof(AuthenticatorData), AuthenticatorData), (nameof(Signature), SdkRedaction.Secret(Signature)), (nameof(Client), Client));
}

public sealed record PoolEmailSignIn(
    string Identifier,
    bool SignUp = false,
    PoolClientInfo? Client = null);

public sealed record PoolEmailSignInDelivery(
    string To,
    string Token,
    string Code,
    DateTimeOffset ExpiresAt,
    string? UserId = null)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder, (nameof(To), To), (nameof(Token), SdkRedaction.Secret(Token)), (nameof(Code), SdkRedaction.Secret(Code)), (nameof(ExpiresAt), ExpiresAt), (nameof(UserId), UserId));
}

public sealed record PoolEmailSignInStart(
    string ChallengeToken,
    DateTimeOffset ExpiresAt,
    PoolEmailSignInDelivery? Delivery = null)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder, (nameof(ChallengeToken), SdkRedaction.Secret(ChallengeToken)), (nameof(ExpiresAt), ExpiresAt), (nameof(Delivery), Delivery));
}

public sealed record PoolEmailSignInFinish(
    string? Token = null,
    string? ChallengeToken = null,
    string? Code = null,
    PoolClientInfo? Client = null)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder, (nameof(Token), SdkRedaction.Secret(Token)), (nameof(ChallengeToken), SdkRedaction.Secret(ChallengeToken)), (nameof(Code), SdkRedaction.Secret(Code)), (nameof(Client), Client));
}

public sealed record PoolPasskeyDomainPage(
    IReadOnlyList<UserPoolPasskeySettings> Items,
    string? NextCursor = null);

public sealed record PoolAccountExport(
    UserPoolUser User,
    IReadOnlyList<PoolSession> Sessions,
    IReadOnlyList<PoolPasskey> Passkeys,
    IReadOnlyList<PoolImportIdentity> Identities,
    IReadOnlyList<PoolTenantLink> Tenants,
    IReadOnlyList<PoolEvent> Events,
    string? NextEventsCursor = null);

public sealed record PoolSocialStart(
    string AuthorizationUrl,
    string State,
    DateTimeOffset ExpiresAt)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder, (nameof(AuthorizationUrl), SdkRedaction.Secret(AuthorizationUrl)), (nameof(State), SdkRedaction.Secret(State)), (nameof(ExpiresAt), ExpiresAt));
}

public sealed record PoolSocialFinish(
    string State,
    string Code,
    PoolClientInfo? Client = null)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder, (nameof(State), SdkRedaction.Secret(State)), (nameof(Code), SdkRedaction.Secret(Code)), (nameof(Client), Client));
}

public sealed record PoolTenantLink(
    string TenantId,
    DateTimeOffset LinkedAt,
    string? Role = null);

public sealed record PoolEvent(
    string Id,
    string Type,
    DateTimeOffset At,
    string? UserId = null,
    string? SessionId = null,
    string? Ip = null,
    string? Detail = null);

public sealed record PoolEventPage(
    IReadOnlyList<PoolEvent> Items,
    string? NextCursor = null);

public sealed record PoolRevocation(
    long Sequence,
    string SessionId,
    string UserId,
    string Reason,
    DateTimeOffset RevokedAt);

public sealed record PoolRevocationPage(
    IReadOnlyList<PoolRevocation> Items,
    long Cursor,
    bool Reset);

public sealed record PoolPublicKey(
    [property: JsonPropertyName("kid")] string KeyId,
    [property: JsonPropertyName("crv")] string Curve,
    string X,
    string Y);

public sealed record PoolImportPasskey(
    string CredentialId,
    string PublicKeyCose,
    long? SignCount = null,
    string? Name = null,
    DateTimeOffset? CreatedAt = null,
    string? RpId = null);

public sealed record PoolImportIdentity(
    string Provider,
    string Subject);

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
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder, (nameof(Id), Id), (nameof(Email), Email), (nameof(EmailVerified), EmailVerified), (nameof(Username), Username), (nameof(Name), Name), (nameof(Metadata), Metadata), (nameof(PasswordHash), SdkRedaction.Secret(PasswordHash)), (nameof(Disabled), Disabled), (nameof(TotpSecret), SdkRedaction.Secret(TotpSecret)), (nameof(RecoveryCodeHashes), SdkRedaction.Secrets(RecoveryCodeHashes)), (nameof(Passkeys), Passkeys), (nameof(Identities), Identities), (nameof(CreatedAt), CreatedAt));
}

public sealed record PoolImportRow(
    int Index,
    string Status,
    string? Id = null,
    string? Code = null,
    string? Message = null);

public sealed record PoolImportResult(
    int Created,
    int Updated,
    int Unchanged,
    int Failed,
    IReadOnlyList<PoolImportRow> Rows);

public sealed record PoolExportPage(
    IReadOnlyList<PoolImportUser> Users,
    string? NextCursor = null);

public sealed record UserPoolList(
    IReadOnlyList<UserPoolInfo> Items);

public sealed record PoolSessionList(
    IReadOnlyList<PoolSession> Items);

public sealed record PoolPasskeyList(
    IReadOnlyList<PoolPasskey> Items);

public sealed record PoolTenantLinkList(
    IReadOnlyList<PoolTenantLink> Items);

public sealed record PoolPublicKeys(
    IReadOnlyList<PoolPublicKey> Keys);

public sealed record PoolDeleted(
    string Id,
    bool Deleted);

public sealed record PoolRevoked(
    int Sessions);

public sealed record PoolDeliveryResult(
    PoolDelivery? Delivery = null);

public sealed record PoolRecoveryCodes(
    IReadOnlyList<string> RecoveryCodes)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder, (nameof(RecoveryCodes), SdkRedaction.Secrets(RecoveryCodes)));
}

public sealed record PoolPasskeyDomain(
    string RpName,
    IReadOnlyList<string> Origins);

public sealed record PoolImportRequest(
    IReadOnlyList<PoolImportUser> Users,
    bool UpdateExisting = false,
    bool ReplaceUnverified = false);

public readonly union PoolAccountExportOutcome(PoolAccountExport, ApiFailure) : ISdkOutcome<PoolAccountExportOutcome>
{
    static PoolAccountExportOutcome ISdkOutcome<PoolAccountExportOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union PoolDeletedOutcome(PoolDeleted, ApiFailure) : ISdkOutcome<PoolDeletedOutcome>
{
    static PoolDeletedOutcome ISdkOutcome<PoolDeletedOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union PoolDeliveryResultOutcome(PoolDeliveryResult, ApiFailure) : ISdkOutcome<PoolDeliveryResultOutcome>
{
    static PoolDeliveryResultOutcome ISdkOutcome<PoolDeliveryResultOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union PoolEmailSignInStartOutcome(PoolEmailSignInStart, ApiFailure) : ISdkOutcome<PoolEmailSignInStartOutcome>
{
    static PoolEmailSignInStartOutcome ISdkOutcome<PoolEmailSignInStartOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union PoolEventPageOutcome(PoolEventPage, ApiFailure) : ISdkOutcome<PoolEventPageOutcome>
{
    static PoolEventPageOutcome ISdkOutcome<PoolEventPageOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union PoolExportPageOutcome(PoolExportPage, ApiFailure) : ISdkOutcome<PoolExportPageOutcome>
{
    static PoolExportPageOutcome ISdkOutcome<PoolExportPageOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union PoolImportResultOutcome(PoolImportResult, ApiFailure) : ISdkOutcome<PoolImportResultOutcome>
{
    static PoolImportResultOutcome ISdkOutcome<PoolImportResultOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union PoolPasskeyOutcome(PoolPasskey, ApiFailure) : ISdkOutcome<PoolPasskeyOutcome>
{
    static PoolPasskeyOutcome ISdkOutcome<PoolPasskeyOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union PoolPasskeyCeremonyOutcome(PoolPasskeyCeremony, ApiFailure) : ISdkOutcome<PoolPasskeyCeremonyOutcome>
{
    static PoolPasskeyCeremonyOutcome ISdkOutcome<PoolPasskeyCeremonyOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union PoolPasskeyDomainPageOutcome(PoolPasskeyDomainPage, ApiFailure) : ISdkOutcome<PoolPasskeyDomainPageOutcome>
{
    static PoolPasskeyDomainPageOutcome ISdkOutcome<PoolPasskeyDomainPageOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union PoolPasskeyListOutcome(PoolPasskeyList, ApiFailure) : ISdkOutcome<PoolPasskeyListOutcome>
{
    static PoolPasskeyListOutcome ISdkOutcome<PoolPasskeyListOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union PoolPublicKeysOutcome(PoolPublicKeys, ApiFailure) : ISdkOutcome<PoolPublicKeysOutcome>
{
    static PoolPublicKeysOutcome ISdkOutcome<PoolPublicKeysOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union PoolRecoveryCodesOutcome(PoolRecoveryCodes, ApiFailure) : ISdkOutcome<PoolRecoveryCodesOutcome>
{
    static PoolRecoveryCodesOutcome ISdkOutcome<PoolRecoveryCodesOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union PoolRevocationPageOutcome(PoolRevocationPage, ApiFailure) : ISdkOutcome<PoolRevocationPageOutcome>
{
    static PoolRevocationPageOutcome ISdkOutcome<PoolRevocationPageOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union PoolRevokedOutcome(PoolRevoked, ApiFailure) : ISdkOutcome<PoolRevokedOutcome>
{
    static PoolRevokedOutcome ISdkOutcome<PoolRevokedOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union PoolSessionListOutcome(PoolSessionList, ApiFailure) : ISdkOutcome<PoolSessionListOutcome>
{
    static PoolSessionListOutcome ISdkOutcome<PoolSessionListOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union PoolSessionTokensOutcome(PoolSessionTokens, ApiFailure) : ISdkOutcome<PoolSessionTokensOutcome>
{
    static PoolSessionTokensOutcome ISdkOutcome<PoolSessionTokensOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union PoolSignInResultOutcome(PoolSignInResult, ApiFailure) : ISdkOutcome<PoolSignInResultOutcome>
{
    static PoolSignInResultOutcome ISdkOutcome<PoolSignInResultOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union PoolSignUpResultOutcome(PoolSignUpResult, ApiFailure) : ISdkOutcome<PoolSignUpResultOutcome>
{
    static PoolSignUpResultOutcome ISdkOutcome<PoolSignUpResultOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union PoolSocialStartOutcome(PoolSocialStart, ApiFailure) : ISdkOutcome<PoolSocialStartOutcome>
{
    static PoolSocialStartOutcome ISdkOutcome<PoolSocialStartOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union PoolTenantLinkOutcome(PoolTenantLink, ApiFailure) : ISdkOutcome<PoolTenantLinkOutcome>
{
    static PoolTenantLinkOutcome ISdkOutcome<PoolTenantLinkOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union PoolTenantLinkListOutcome(PoolTenantLinkList, ApiFailure) : ISdkOutcome<PoolTenantLinkListOutcome>
{
    static PoolTenantLinkListOutcome ISdkOutcome<PoolTenantLinkListOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union PoolTotpSetupOutcome(PoolTotpSetup, ApiFailure) : ISdkOutcome<PoolTotpSetupOutcome>
{
    static PoolTotpSetupOutcome ISdkOutcome<PoolTotpSetupOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union PoolUserPageOutcome(PoolUserPage, ApiFailure) : ISdkOutcome<PoolUserPageOutcome>
{
    static PoolUserPageOutcome ISdkOutcome<PoolUserPageOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union PoolVerifiedSessionOutcome(PoolVerifiedSession, ApiFailure) : ISdkOutcome<PoolVerifiedSessionOutcome>
{
    static PoolVerifiedSessionOutcome ISdkOutcome<PoolVerifiedSessionOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union UserPoolInfoOutcome(UserPoolInfo, ApiFailure) : ISdkOutcome<UserPoolInfoOutcome>
{
    static UserPoolInfoOutcome ISdkOutcome<UserPoolInfoOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union UserPoolListOutcome(UserPoolList, ApiFailure) : ISdkOutcome<UserPoolListOutcome>
{
    static UserPoolListOutcome ISdkOutcome<UserPoolListOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union UserPoolPasskeySettingsOutcome(UserPoolPasskeySettings, ApiFailure) : ISdkOutcome<UserPoolPasskeySettingsOutcome>
{
    static UserPoolPasskeySettingsOutcome ISdkOutcome<UserPoolPasskeySettingsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union UserPoolUserOutcome(UserPoolUser, ApiFailure) : ISdkOutcome<UserPoolUserOutcome>
{
    static UserPoolUserOutcome ISdkOutcome<UserPoolUserOutcome>.FromFailure(ApiFailure failure) => failure;
}

internal sealed record PoolLinkTenantBody(string? Role);

internal sealed record PoolSignOutBody(string RefreshToken);

internal sealed record PoolRefreshSessionBody(string RefreshToken, PoolClientInfo? Client);

internal sealed record PoolVerifySessionBody(string AccessToken);

internal sealed record PoolStartPasswordResetBody(string Identifier, PoolClientInfo? Client);

internal sealed record PoolStartEmailVerificationBody(string Identifier, PoolClientInfo? Client);

internal sealed record PoolStartTotpBody(string AccessToken);

internal sealed record PoolConfirmTotpBody(string AccessToken, string Code);

internal sealed record PoolRenewRecoveryCodesBody(string AccessToken, string Code);

internal sealed record PoolDisableTotpBody(string AccessToken, string Code);

internal sealed record PoolStartPasskeyBody(string AccessToken);

internal sealed record PoolStartPasskeySignInBody(PoolClientInfo? Client);

internal sealed record PoolStartPasskeyOnBody(string AccessToken, string RpId);

internal sealed record PoolStartPasskeySignInOnBody(string RpId, PoolClientInfo? Client);

internal sealed record PoolListOwnSessionsBody(string AccessToken);

internal sealed record PoolEndOwnSessionBody(string AccessToken, string SessionId);

internal sealed record PoolSignOutEverywhereBody(string AccessToken, bool KeepCurrent);

internal sealed record PoolUpdateOwnNameBody(string AccessToken, string Name);

internal sealed record PoolListOwnPasskeysBody(string AccessToken);

internal sealed record PoolDeleteOwnPasskeyBody(string AccessToken, string PasskeyId);

internal sealed record PoolExportOwnAccountBody(string AccessToken, string? EventsCursor);

internal sealed record PoolStartSocialSignInBody(string RedirectUri, PoolClientInfo? Client);
