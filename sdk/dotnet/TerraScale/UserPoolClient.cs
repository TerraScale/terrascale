using System.Globalization;

namespace TerraScale;

public sealed class UserPoolsClient
{
    private readonly SdkTransport _transport;
    private readonly string _projectId;

    internal UserPoolsClient(SdkTransport transport, string projectId)
    {
        _transport = transport;
        _projectId = projectId;
    }

    public Task<UserPoolListOutcome> ListAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<UserPoolList, UserPoolListOutcome>(
            $"{ProjectsClient.ProjectPath(_projectId)}/user-pools", SdkWireJsonContext.Default.UserPoolList, static body => body, cancellationToken);

    public UserPoolClient Pool(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return new UserPoolClient(_transport, _projectId, name);
    }
}

public sealed class UserPoolClient
{
    private readonly SdkTransport _transport;
    private readonly string _path;

    internal UserPoolClient(SdkTransport transport, string projectId, string name)
    {
        _transport = transport;
        _path = $"{ProjectsClient.ProjectPath(projectId)}/user-pools/{SdkPath.Segment(name)}";
    }

    public Task<UserPoolInfoOutcome> SaveAsync(SaveUserPoolOptions request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<SaveUserPoolOptions, UserPoolInfo, UserPoolInfoOutcome>(
            HttpMethod.Put, $"{_path}{Query(("regions", request.Regions is { Count: > 0 } regions ? string.Join(',', regions) : null))}", request, SdkWireJsonContext.Default.SaveUserPoolOptions, SdkWireJsonContext.Default.UserPoolInfo, static body => body, cancellationToken);
    }

    public Task<UserPoolInfoOutcome> GetAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<UserPoolInfo, UserPoolInfoOutcome>($"{_path}", SdkWireJsonContext.Default.UserPoolInfo, static body => body, cancellationToken);

    public Task<PoolDeletedOutcome> DeleteAsync(string confirm, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<PoolDeleted, PoolDeletedOutcome>($"{_path}{Query(("confirm", confirm))}", SdkWireJsonContext.Default.PoolDeleted, static body => body, cancellationToken);

    public Task<PoolPublicKeysOutcome> RotateKeysAsync(CancellationToken cancellationToken = default) =>
        _transport.PostEmptyAsync<PoolPublicKeys, PoolPublicKeysOutcome>($"{_path}/keys/rotate", SdkWireJsonContext.Default.PoolPublicKeys, static body => body, cancellationToken);

    public Task<PoolPublicKeysOutcome> PublicKeysAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<PoolPublicKeys, PoolPublicKeysOutcome>($"{_path}/jwks", SdkWireJsonContext.Default.PoolPublicKeys, static body => body, cancellationToken);

    public Task<PoolPasskeyDomainPageOutcome> ListPasskeyDomainsAsync(int? limit = null, string? cursor = null, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<PoolPasskeyDomainPage, PoolPasskeyDomainPageOutcome>($"{_path}/passkey-domains{Query(("limit", limit?.ToString(CultureInfo.InvariantCulture)), ("cursor", cursor))}", SdkWireJsonContext.Default.PoolPasskeyDomainPage, static body => body, cancellationToken);

    public Task<UserPoolPasskeySettingsOutcome> SavePasskeyDomainAsync(string rpId, PoolPasskeyDomain request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<PoolPasskeyDomain, UserPoolPasskeySettings, UserPoolPasskeySettingsOutcome>(
            HttpMethod.Put, $"{_path}/passkey-domains/{SdkPath.Segment(rpId)}", request, SdkWireJsonContext.Default.PoolPasskeyDomain, SdkWireJsonContext.Default.UserPoolPasskeySettings, static body => body, cancellationToken);
    }

    public Task<PoolDeletedOutcome> DeletePasskeyDomainAsync(string rpId, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<PoolDeleted, PoolDeletedOutcome>($"{_path}/passkey-domains/{SdkPath.Segment(rpId)}", SdkWireJsonContext.Default.PoolDeleted, static body => body, cancellationToken);

    public Task<PoolUserPageOutcome> ListUsersAsync(int? limit = null, string? cursor = null, string? email = null, string? username = null, string? tenantId = null, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<PoolUserPage, PoolUserPageOutcome>($"{_path}/users{Query(("limit", limit?.ToString(CultureInfo.InvariantCulture)), ("cursor", cursor), ("email", email), ("username", username), ("tenantId", tenantId))}", SdkWireJsonContext.Default.PoolUserPage, static body => body, cancellationToken);

    public Task<UserPoolUserOutcome> CreateUserAsync(CreatePoolUser request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<CreatePoolUser, UserPoolUser, UserPoolUserOutcome>(
            HttpMethod.Post, $"{_path}/users", request, SdkWireJsonContext.Default.CreatePoolUser, SdkWireJsonContext.Default.UserPoolUser, static body => body, cancellationToken);
    }

    public Task<UserPoolUserOutcome> GetUserAsync(string userId, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<UserPoolUser, UserPoolUserOutcome>($"{_path}/users/{SdkPath.Segment(userId)}", SdkWireJsonContext.Default.UserPoolUser, static body => body, cancellationToken);

    public Task<UserPoolUserOutcome> UpdateUserAsync(string userId, UpdatePoolUser request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<UpdatePoolUser, UserPoolUser, UserPoolUserOutcome>(
            HttpMethod.Patch, $"{_path}/users/{SdkPath.Segment(userId)}", request, SdkWireJsonContext.Default.UpdatePoolUser, SdkWireJsonContext.Default.UserPoolUser, static body => body, cancellationToken);
    }

    public Task<PoolDeletedOutcome> DeleteUserAsync(string userId, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<PoolDeleted, PoolDeletedOutcome>($"{_path}/users/{SdkPath.Segment(userId)}", SdkWireJsonContext.Default.PoolDeleted, static body => body, cancellationToken);

    public Task<UserPoolUserOutcome> DisableUserAsync(string userId, CancellationToken cancellationToken = default) =>
        _transport.PostEmptyAsync<UserPoolUser, UserPoolUserOutcome>($"{_path}/users/{SdkPath.Segment(userId)}/disable", SdkWireJsonContext.Default.UserPoolUser, static body => body, cancellationToken);

    public Task<UserPoolUserOutcome> EnableUserAsync(string userId, CancellationToken cancellationToken = default) =>
        _transport.PostEmptyAsync<UserPoolUser, UserPoolUserOutcome>($"{_path}/users/{SdkPath.Segment(userId)}/enable", SdkWireJsonContext.Default.UserPoolUser, static body => body, cancellationToken);

    public Task<PoolSessionListOutcome> ListSessionsAsync(string userId, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<PoolSessionList, PoolSessionListOutcome>($"{_path}/users/{SdkPath.Segment(userId)}/sessions", SdkWireJsonContext.Default.PoolSessionList, static body => body, cancellationToken);

    public Task<PoolRevokedOutcome> RevokeUserSessionsAsync(string userId, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<PoolRevoked, PoolRevokedOutcome>($"{_path}/users/{SdkPath.Segment(userId)}/sessions", SdkWireJsonContext.Default.PoolRevoked, static body => body, cancellationToken);

    public Task<PoolRevokedOutcome> RevokeSessionAsync(string sessionId, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<PoolRevoked, PoolRevokedOutcome>($"{_path}/sessions/{SdkPath.Segment(sessionId)}", SdkWireJsonContext.Default.PoolRevoked, static body => body, cancellationToken);

    public Task<UserPoolUserOutcome> RemoveUserTotpAsync(string userId, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<UserPoolUser, UserPoolUserOutcome>($"{_path}/users/{SdkPath.Segment(userId)}/totp", SdkWireJsonContext.Default.UserPoolUser, static body => body, cancellationToken);

    public Task<PoolPasskeyListOutcome> ListPasskeysAsync(string userId, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<PoolPasskeyList, PoolPasskeyListOutcome>($"{_path}/users/{SdkPath.Segment(userId)}/passkeys", SdkWireJsonContext.Default.PoolPasskeyList, static body => body, cancellationToken);

    public Task<PoolDeletedOutcome> DeletePasskeyAsync(string userId, string passkeyId, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<PoolDeleted, PoolDeletedOutcome>($"{_path}/users/{SdkPath.Segment(userId)}/passkeys/{SdkPath.Segment(passkeyId)}", SdkWireJsonContext.Default.PoolDeleted, static body => body, cancellationToken);

    public Task<PoolTenantLinkListOutcome> ListTenantLinksAsync(string userId, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<PoolTenantLinkList, PoolTenantLinkListOutcome>($"{_path}/users/{SdkPath.Segment(userId)}/tenants", SdkWireJsonContext.Default.PoolTenantLinkList, static body => body, cancellationToken);

    public Task<PoolTenantLinkOutcome> LinkTenantAsync(string userId, string tenantId, string? role = null, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<PoolLinkTenantBody, PoolTenantLink, PoolTenantLinkOutcome>(
            HttpMethod.Put, $"{_path}/users/{SdkPath.Segment(userId)}/tenants/{SdkPath.Segment(tenantId)}", new PoolLinkTenantBody(role), SdkWireJsonContext.Default.PoolLinkTenantBody, SdkWireJsonContext.Default.PoolTenantLink, static body => body, cancellationToken);

    public Task<PoolDeletedOutcome> UnlinkTenantAsync(string userId, string tenantId, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<PoolDeleted, PoolDeletedOutcome>($"{_path}/users/{SdkPath.Segment(userId)}/tenants/{SdkPath.Segment(tenantId)}", SdkWireJsonContext.Default.PoolDeleted, static body => body, cancellationToken);

    public Task<PoolEventPageOutcome> EventsAsync(string? userId = null, int? limit = null, string? cursor = null, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<PoolEventPage, PoolEventPageOutcome>($"{_path}/events{Query(("userId", userId), ("limit", limit?.ToString(CultureInfo.InvariantCulture)), ("cursor", cursor))}", SdkWireJsonContext.Default.PoolEventPage, static body => body, cancellationToken);

    public Task<PoolExportPageOutcome> ExportUsersAsync(int? limit = null, string? cursor = null, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<PoolExportPage, PoolExportPageOutcome>($"{_path}/export{Query(("limit", limit?.ToString(CultureInfo.InvariantCulture)), ("cursor", cursor))}", SdkWireJsonContext.Default.PoolExportPage, static body => body, cancellationToken);

    public Task<PoolExportPageOutcome> ExportUsersWithSecretsAsync(int? limit = null, string? cursor = null, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<PoolExportPage, PoolExportPageOutcome>($"{_path}/export/secrets{Query(("limit", limit?.ToString(CultureInfo.InvariantCulture)), ("cursor", cursor))}", SdkWireJsonContext.Default.PoolExportPage, static body => body, cancellationToken);

    public Task<PoolImportResultOutcome> ImportUsersAsync(PoolImportRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<PoolImportRequest, PoolImportResult, PoolImportResultOutcome>(
            HttpMethod.Post, $"{_path}/import", request, SdkWireJsonContext.Default.PoolImportRequest, SdkWireJsonContext.Default.PoolImportResult, static body => body, cancellationToken);
    }

    public Task<PoolRevocationPageOutcome> RevocationsAsync(long? after = null, int? waitSeconds = null, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<PoolRevocationPage, PoolRevocationPageOutcome>($"{_path}/revocations{Query(("after", after?.ToString(CultureInfo.InvariantCulture)), ("waitSeconds", waitSeconds?.ToString(CultureInfo.InvariantCulture)))}", SdkWireJsonContext.Default.PoolRevocationPage, static body => body, cancellationToken);

    public Task<PoolSignUpResultOutcome> SignUpAsync(PoolSignUp request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<PoolSignUp, PoolSignUpResult, PoolSignUpResultOutcome>(
            HttpMethod.Post, $"{_path}/sign-up", request, SdkWireJsonContext.Default.PoolSignUp, SdkWireJsonContext.Default.PoolSignUpResult, static body => body, cancellationToken);
    }

    public Task<PoolSignInResultOutcome> SignInAsync(PoolSignIn request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<PoolSignIn, PoolSignInResult, PoolSignInResultOutcome>(
            HttpMethod.Post, $"{_path}/sign-in", request, SdkWireJsonContext.Default.PoolSignIn, SdkWireJsonContext.Default.PoolSignInResult, static body => body, cancellationToken);
    }

    public Task<PoolSignInResultOutcome> SignInWithMfaAsync(PoolMfaSignIn request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<PoolMfaSignIn, PoolSignInResult, PoolSignInResultOutcome>(
            HttpMethod.Post, $"{_path}/sign-in/mfa", request, SdkWireJsonContext.Default.PoolMfaSignIn, SdkWireJsonContext.Default.PoolSignInResult, static body => body, cancellationToken);
    }

    public Task<PoolRevokedOutcome> SignOutAsync(string refreshToken, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<PoolSignOutBody, PoolRevoked, PoolRevokedOutcome>(
            HttpMethod.Post, $"{_path}/sign-out", new PoolSignOutBody(refreshToken), SdkWireJsonContext.Default.PoolSignOutBody, SdkWireJsonContext.Default.PoolRevoked, static body => body, cancellationToken);

    public Task<PoolSessionTokensOutcome> RefreshSessionAsync(string refreshToken, PoolClientInfo? client = null, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<PoolRefreshSessionBody, PoolSessionTokens, PoolSessionTokensOutcome>(
            HttpMethod.Post, $"{_path}/sessions/refresh", new PoolRefreshSessionBody(refreshToken, client), SdkWireJsonContext.Default.PoolRefreshSessionBody, SdkWireJsonContext.Default.PoolSessionTokens, static body => body, cancellationToken);

    public Task<PoolVerifiedSessionOutcome> VerifySessionAsync(string accessToken, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<PoolVerifySessionBody, PoolVerifiedSession, PoolVerifiedSessionOutcome>(
            HttpMethod.Post, $"{_path}/sessions/verify", new PoolVerifySessionBody(accessToken), SdkWireJsonContext.Default.PoolVerifySessionBody, SdkWireJsonContext.Default.PoolVerifiedSession, static body => body, cancellationToken);

    public Task<PoolSignInResultOutcome> ChangePasswordAsync(PoolPasswordChange request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<PoolPasswordChange, PoolSignInResult, PoolSignInResultOutcome>(
            HttpMethod.Post, $"{_path}/password/change", request, SdkWireJsonContext.Default.PoolPasswordChange, SdkWireJsonContext.Default.PoolSignInResult, static body => body, cancellationToken);
    }

    public Task<PoolDeliveryResultOutcome> StartPasswordResetAsync(string identifier, PoolClientInfo? client = null, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<PoolStartPasswordResetBody, PoolDeliveryResult, PoolDeliveryResultOutcome>(
            HttpMethod.Post, $"{_path}/password/forgot", new PoolStartPasswordResetBody(identifier, client), SdkWireJsonContext.Default.PoolStartPasswordResetBody, SdkWireJsonContext.Default.PoolDeliveryResult, static body => body, cancellationToken);

    public Task<UserPoolUserOutcome> ResetPasswordAsync(PoolPasswordReset request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<PoolPasswordReset, UserPoolUser, UserPoolUserOutcome>(
            HttpMethod.Post, $"{_path}/password/reset", request, SdkWireJsonContext.Default.PoolPasswordReset, SdkWireJsonContext.Default.UserPoolUser, static body => body, cancellationToken);
    }

    public Task<PoolDeliveryResultOutcome> StartEmailVerificationAsync(string identifier, PoolClientInfo? client = null, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<PoolStartEmailVerificationBody, PoolDeliveryResult, PoolDeliveryResultOutcome>(
            HttpMethod.Post, $"{_path}/email/verification", new PoolStartEmailVerificationBody(identifier, client), SdkWireJsonContext.Default.PoolStartEmailVerificationBody, SdkWireJsonContext.Default.PoolDeliveryResult, static body => body, cancellationToken);

    public Task<UserPoolUserOutcome> VerifyEmailAsync(PoolEmailVerification request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<PoolEmailVerification, UserPoolUser, UserPoolUserOutcome>(
            HttpMethod.Post, $"{_path}/email/verify", request, SdkWireJsonContext.Default.PoolEmailVerification, SdkWireJsonContext.Default.UserPoolUser, static body => body, cancellationToken);
    }

    public Task<PoolTotpSetupOutcome> StartTotpAsync(string accessToken, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<PoolStartTotpBody, PoolTotpSetup, PoolTotpSetupOutcome>(
            HttpMethod.Post, $"{_path}/totp/start", new PoolStartTotpBody(accessToken), SdkWireJsonContext.Default.PoolStartTotpBody, SdkWireJsonContext.Default.PoolTotpSetup, static body => body, cancellationToken);

    public Task<PoolRecoveryCodesOutcome> ConfirmTotpAsync(string accessToken, string code, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<PoolConfirmTotpBody, PoolRecoveryCodes, PoolRecoveryCodesOutcome>(
            HttpMethod.Post, $"{_path}/totp/confirm", new PoolConfirmTotpBody(accessToken, code), SdkWireJsonContext.Default.PoolConfirmTotpBody, SdkWireJsonContext.Default.PoolRecoveryCodes, static body => body, cancellationToken);

    public Task<PoolRecoveryCodesOutcome> RenewRecoveryCodesAsync(string accessToken, string code, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<PoolRenewRecoveryCodesBody, PoolRecoveryCodes, PoolRecoveryCodesOutcome>(
            HttpMethod.Post, $"{_path}/totp/recovery-codes", new PoolRenewRecoveryCodesBody(accessToken, code), SdkWireJsonContext.Default.PoolRenewRecoveryCodesBody, SdkWireJsonContext.Default.PoolRecoveryCodes, static body => body, cancellationToken);

    public Task<UserPoolUserOutcome> DisableTotpAsync(string accessToken, string code, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<PoolDisableTotpBody, UserPoolUser, UserPoolUserOutcome>(
            HttpMethod.Post, $"{_path}/totp/disable", new PoolDisableTotpBody(accessToken, code), SdkWireJsonContext.Default.PoolDisableTotpBody, SdkWireJsonContext.Default.UserPoolUser, static body => body, cancellationToken);

    public Task<PoolPasskeyCeremonyOutcome> StartPasskeyAsync(string accessToken, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<PoolStartPasskeyBody, PoolPasskeyCeremony, PoolPasskeyCeremonyOutcome>(
            HttpMethod.Post, $"{_path}/passkeys/start", new PoolStartPasskeyBody(accessToken), SdkWireJsonContext.Default.PoolStartPasskeyBody, SdkWireJsonContext.Default.PoolPasskeyCeremony, static body => body, cancellationToken);

    public Task<PoolPasskeyOutcome> FinishPasskeyAsync(PoolPasskeyRegistration request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<PoolPasskeyRegistration, PoolPasskey, PoolPasskeyOutcome>(
            HttpMethod.Post, $"{_path}/passkeys/finish", request, SdkWireJsonContext.Default.PoolPasskeyRegistration, SdkWireJsonContext.Default.PoolPasskey, static body => body, cancellationToken);
    }

    public Task<PoolPasskeyCeremonyOutcome> StartPasskeySignInAsync(PoolClientInfo? client = null, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<PoolStartPasskeySignInBody, PoolPasskeyCeremony, PoolPasskeyCeremonyOutcome>(
            HttpMethod.Post, $"{_path}/passkeys/sign-in/start", new PoolStartPasskeySignInBody(client), SdkWireJsonContext.Default.PoolStartPasskeySignInBody, SdkWireJsonContext.Default.PoolPasskeyCeremony, static body => body, cancellationToken);

    public Task<PoolSignInResultOutcome> FinishPasskeySignInAsync(PoolPasskeyAssertion request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<PoolPasskeyAssertion, PoolSignInResult, PoolSignInResultOutcome>(
            HttpMethod.Post, $"{_path}/passkeys/sign-in/finish", request, SdkWireJsonContext.Default.PoolPasskeyAssertion, SdkWireJsonContext.Default.PoolSignInResult, static body => body, cancellationToken);
    }

    public Task<PoolPasskeyCeremonyOutcome> StartPasskeyOnAsync(string accessToken, string rpId, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<PoolStartPasskeyOnBody, PoolPasskeyCeremony, PoolPasskeyCeremonyOutcome>(
            HttpMethod.Post, $"{_path}/passkeys/start", new PoolStartPasskeyOnBody(accessToken, rpId), SdkWireJsonContext.Default.PoolStartPasskeyOnBody, SdkWireJsonContext.Default.PoolPasskeyCeremony, static body => body, cancellationToken);

    public Task<PoolPasskeyCeremonyOutcome> StartPasskeySignInOnAsync(string rpId, PoolClientInfo? client = null, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<PoolStartPasskeySignInOnBody, PoolPasskeyCeremony, PoolPasskeyCeremonyOutcome>(
            HttpMethod.Post, $"{_path}/passkeys/sign-in/start", new PoolStartPasskeySignInOnBody(rpId, client), SdkWireJsonContext.Default.PoolStartPasskeySignInOnBody, SdkWireJsonContext.Default.PoolPasskeyCeremony, static body => body, cancellationToken);

    public Task<PoolEmailSignInStartOutcome> StartEmailSignInAsync(PoolEmailSignIn request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<PoolEmailSignIn, PoolEmailSignInStart, PoolEmailSignInStartOutcome>(
            HttpMethod.Post, $"{_path}/email/sign-in/start", request, SdkWireJsonContext.Default.PoolEmailSignIn, SdkWireJsonContext.Default.PoolEmailSignInStart, static body => body, cancellationToken);
    }

    public Task<PoolSignInResultOutcome> FinishEmailSignInAsync(PoolEmailSignInFinish request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<PoolEmailSignInFinish, PoolSignInResult, PoolSignInResultOutcome>(
            HttpMethod.Post, $"{_path}/email/sign-in/finish", request, SdkWireJsonContext.Default.PoolEmailSignInFinish, SdkWireJsonContext.Default.PoolSignInResult, static body => body, cancellationToken);
    }

    public Task<PoolSessionListOutcome> ListOwnSessionsAsync(string accessToken, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<PoolListOwnSessionsBody, PoolSessionList, PoolSessionListOutcome>(
            HttpMethod.Post, $"{_path}/account/sessions", new PoolListOwnSessionsBody(accessToken), SdkWireJsonContext.Default.PoolListOwnSessionsBody, SdkWireJsonContext.Default.PoolSessionList, static body => body, cancellationToken);

    public Task<PoolRevokedOutcome> EndOwnSessionAsync(string accessToken, string sessionId, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<PoolEndOwnSessionBody, PoolRevoked, PoolRevokedOutcome>(
            HttpMethod.Post, $"{_path}/account/sessions/end", new PoolEndOwnSessionBody(accessToken, sessionId), SdkWireJsonContext.Default.PoolEndOwnSessionBody, SdkWireJsonContext.Default.PoolRevoked, static body => body, cancellationToken);

    public Task<PoolRevokedOutcome> SignOutEverywhereAsync(string accessToken, bool keepCurrent, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<PoolSignOutEverywhereBody, PoolRevoked, PoolRevokedOutcome>(
            HttpMethod.Post, $"{_path}/account/sign-out-everywhere", new PoolSignOutEverywhereBody(accessToken, keepCurrent), SdkWireJsonContext.Default.PoolSignOutEverywhereBody, SdkWireJsonContext.Default.PoolRevoked, static body => body, cancellationToken);

    public Task<UserPoolUserOutcome> UpdateOwnNameAsync(string accessToken, string name, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<PoolUpdateOwnNameBody, UserPoolUser, UserPoolUserOutcome>(
            HttpMethod.Post, $"{_path}/account/update", new PoolUpdateOwnNameBody(accessToken, name), SdkWireJsonContext.Default.PoolUpdateOwnNameBody, SdkWireJsonContext.Default.UserPoolUser, static body => body, cancellationToken);

    public Task<PoolPasskeyListOutcome> ListOwnPasskeysAsync(string accessToken, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<PoolListOwnPasskeysBody, PoolPasskeyList, PoolPasskeyListOutcome>(
            HttpMethod.Post, $"{_path}/account/passkeys", new PoolListOwnPasskeysBody(accessToken), SdkWireJsonContext.Default.PoolListOwnPasskeysBody, SdkWireJsonContext.Default.PoolPasskeyList, static body => body, cancellationToken);

    public Task<PoolDeletedOutcome> DeleteOwnPasskeyAsync(string accessToken, string passkeyId, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<PoolDeleteOwnPasskeyBody, PoolDeleted, PoolDeletedOutcome>(
            HttpMethod.Post, $"{_path}/account/passkeys/delete", new PoolDeleteOwnPasskeyBody(accessToken, passkeyId), SdkWireJsonContext.Default.PoolDeleteOwnPasskeyBody, SdkWireJsonContext.Default.PoolDeleted, static body => body, cancellationToken);

    public Task<PoolAccountExportOutcome> ExportOwnAccountAsync(string accessToken, string? eventsCursor = null, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<PoolExportOwnAccountBody, PoolAccountExport, PoolAccountExportOutcome>(
            HttpMethod.Post, $"{_path}/account/export", new PoolExportOwnAccountBody(accessToken, eventsCursor), SdkWireJsonContext.Default.PoolExportOwnAccountBody, SdkWireJsonContext.Default.PoolAccountExport, static body => body, cancellationToken);

    public Task<PoolSocialStartOutcome> StartSocialSignInAsync(string provider, string redirectUri, PoolClientInfo? client = null, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<PoolStartSocialSignInBody, PoolSocialStart, PoolSocialStartOutcome>(
            HttpMethod.Post, $"{_path}/social/{SdkPath.Segment(provider)}/start", new PoolStartSocialSignInBody(redirectUri, client), SdkWireJsonContext.Default.PoolStartSocialSignInBody, SdkWireJsonContext.Default.PoolSocialStart, static body => body, cancellationToken);

    public Task<PoolSignInResultOutcome> FinishSocialSignInAsync(string provider, PoolSocialFinish request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<PoolSocialFinish, PoolSignInResult, PoolSignInResultOutcome>(
            HttpMethod.Post, $"{_path}/social/{SdkPath.Segment(provider)}/finish", request, SdkWireJsonContext.Default.PoolSocialFinish, SdkWireJsonContext.Default.PoolSignInResult, static body => body, cancellationToken);
    }

    private static string Query(params ReadOnlySpan<(string Name, string? Value)> values)
    {
        var query = string.Empty;
        foreach (var (name, value) in values)
        {
            if (value is { Length: > 0 })
            {
                query += $"{(query.Length == 0 ? '?' : '&')}{name}={Uri.EscapeDataString(value)}";
            }
        }

        return query;
    }
}
