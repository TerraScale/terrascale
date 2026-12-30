namespace TerraScale.Server.Features.UserPools;

public sealed class PoolSignUpEndpoint(UserPools pools) : PoolEndpoint<PoolSignUpRequest, PoolSignUpResponse>
{
    public override void Configure()
    {
        Post(Root + "/sign-up");
        About("Sign up", "Creates a user with a password. The answer has a verification token that your server sends by email; TerraScale sends nothing. When the pool requires a verified email, there is no session yet. 409 email_taken tells your server that the email is in use: do not show that to the visitor, send an email to the owner of the address instead." + SignInScope, new UserPoolRoute(Grows: true));
    }

    protected override ValueTask<PoolResult<PoolSignUpResponse>> RunAsync(PoolContext pool, PoolSignUpRequest request, CancellationToken cancellationToken) =>
        pools.SignUpAsync(pool, request, cancellationToken);
}

public sealed class PoolSignInEndpoint(UserPools pools) : PoolEndpoint<PoolSignInRequest, PoolSignInResponse>
{
    public override void Configure()
    {
        Post(Root + "/sign-in");
        About("Sign in with a password", "identifier is an email or a username. The answer is signed_in with a session, or mfa_required with a challenge. An unknown user, a wrong password and a disabled user get the same 401 invalid_credentials after the same work. Send client.ip so that one address cannot lock out a user." + SignInScope);
    }

    protected override ValueTask<PoolResult<PoolSignInResponse>> RunAsync(PoolContext pool, PoolSignInRequest request, CancellationToken cancellationToken) =>
        pools.SignInAsync(pool, request, cancellationToken);
}

public sealed class PoolMfaSignInEndpoint(UserPools pools) : PoolEndpoint<PoolMfaSignInRequest, PoolSignInResponse>
{
    public override void Configure()
    {
        Post(Root + "/sign-in/mfa");
        About("Finish a sign-in with a second factor", "code is from the authenticator app or is a recovery code. A challenge lasts 5 minutes and accepts 5 attempts. Each code works once." + SignInScope);
    }

    protected override ValueTask<PoolResult<PoolSignInResponse>> RunAsync(PoolContext pool, PoolMfaSignInRequest request, CancellationToken cancellationToken) =>
        pools.FinishMfaAsync(pool, request, cancellationToken);
}

public sealed class PoolSignOutEndpoint(UserPools pools) : PoolEndpoint<PoolSignOutRequest, PoolRevoked>
{
    public override void Configure()
    {
        Post(Root + "/sign-out");
        About("Sign out", "Ends the session of the refresh token at once." + SignInScope);
    }

    protected override ValueTask<PoolResult<PoolRevoked>> RunAsync(PoolContext pool, PoolSignOutRequest request, CancellationToken cancellationToken) =>
        pools.SignOutAsync(pool, request, cancellationToken);
}

public sealed class PoolRefreshEndpoint(UserPools pools) : PoolEndpoint<PoolRefreshRequest, PoolSessionTokens>
{
    public override void Configure()
    {
        Post(Root + "/sessions/refresh");
        About("Refresh a session", "Returns a new access token and a new refresh token. A repeat with the earlier token within 30 seconds returns the same refresh token, so a lost answer is safe. Later reuse ends the session." + SignInScope);
    }

    protected override ValueTask<PoolResult<PoolSessionTokens>> RunAsync(PoolContext pool, PoolRefreshRequest request, CancellationToken cancellationToken) =>
        pools.RefreshAsync(pool, request, cancellationToken);
}

public sealed class PoolVerifySessionEndpoint(UserPools pools) : PoolEndpoint<PoolAccessRequest, PoolVerifiedSession>
{
    public override void Configure()
    {
        Post(Root + "/sessions/verify");
        About("Verify an access token", "Checks the token and that the session is still live at this moment. Use the public keys and the revocation stream to verify without a call for each request." + SignInScope, new UserPoolRoute(Reads: true));
    }

    protected override ValueTask<PoolResult<PoolVerifiedSession>> RunAsync(PoolContext pool, PoolAccessRequest request, CancellationToken cancellationToken) =>
        pools.VerifySessionAsync(pool, request.AccessToken, cancellationToken);
}

public sealed class PoolChangePasswordEndpoint(UserPools pools) : PoolEndpoint<PoolChangePasswordRequest, PoolSignInResponse>
{
    public override void Configure()
    {
        Post(Root + "/password/change");
        About("Change the password", "Checks the current password, ends every session and returns a new one. A user without a password sets one within 15 minutes of a sign-in." + SignInScope);
    }

    protected override ValueTask<PoolResult<PoolSignInResponse>> RunAsync(PoolContext pool, PoolChangePasswordRequest request, CancellationToken cancellationToken) =>
        pools.ChangePasswordAsync(pool, request, cancellationToken);
}

public sealed class PoolForgotPasswordEndpoint(UserPools pools) : PoolEndpoint<PoolIdentifierRequest, PoolDeliveryResponse>
{
    public override void Configure()
    {
        Post(Root + "/password/forgot");
        About("Start a password reset", "Returns delivery with the address and a token that lasts 30 minutes, or no delivery when nothing may be sent. The status and the work are the same in both cases. Show the visitor the same text always." + SignInScope);
    }

    protected override ValueTask<PoolResult<PoolDeliveryResponse>> RunAsync(PoolContext pool, PoolIdentifierRequest request, CancellationToken cancellationToken) =>
        pools.StartMailAsync(pool, request, true, cancellationToken);
}

public sealed class PoolResetPasswordEndpoint(UserPools pools) : PoolEndpoint<PoolResetPasswordRequest, PoolUser>
{
    public override void Configure()
    {
        Post(Root + "/password/reset");
        About("Reset the password", "Uses the token once, sets the password, marks the email as verified, ends every session and lifts the locks of the user, also the one of client.ip." + SignInScope);
    }

    protected override ValueTask<PoolResult<PoolUser>> RunAsync(PoolContext pool, PoolResetPasswordRequest request, CancellationToken cancellationToken) =>
        pools.ResetPasswordAsync(pool, request, cancellationToken);
}

public sealed class PoolStartVerificationEndpoint(UserPools pools) : PoolEndpoint<PoolIdentifierRequest, PoolDeliveryResponse>
{
    public override void Configure()
    {
        Post(Root + "/email/verification");
        About("Start an email verification", "Returns delivery with the address and a token that lasts one day, or no delivery when nothing may be sent. After a change of the email, send the current email or username: the token goes to the pending address." + SignInScope);
    }

    protected override ValueTask<PoolResult<PoolDeliveryResponse>> RunAsync(PoolContext pool, PoolIdentifierRequest request, CancellationToken cancellationToken) =>
        pools.StartMailAsync(pool, request, false, cancellationToken);
}

public sealed class PoolVerifyEmailEndpoint(UserPools pools) : PoolEndpoint<PoolVerifyEmailRequest, PoolUser>
{
    public override void Configure()
    {
        Post(Root + "/email/verify");
        About("Verify the email", "Uses the token once and marks the email as verified; a pending email becomes the email of the user. Send accessToken of a session of the same account, or its password, so that a stranger who signed up with this address does not get it verified. Without either the answer is 403 account_proof_required and the token stays valid." + SignInScope);
    }

    protected override ValueTask<PoolResult<PoolUser>> RunAsync(PoolContext pool, PoolVerifyEmailRequest request, CancellationToken cancellationToken) =>
        pools.ConfirmEmailAsync(pool, request, cancellationToken);
}

public sealed class PoolStartTotpEndpoint(UserPools pools) : PoolEndpoint<PoolAccessRequest, PoolTotpSetup>
{
    public override void Configure()
    {
        Post(Root + "/totp/start");
        About("Start the setup of an authenticator app", "Returns a secret and an otpauth URL for a QR code. Needs a sign-in within the last 15 minutes." + SignInScope);
    }

    protected override ValueTask<PoolResult<PoolTotpSetup>> RunAsync(PoolContext pool, PoolAccessRequest request, CancellationToken cancellationToken) =>
        pools.StartTotpAsync(pool, request.AccessToken, cancellationToken);
}

public sealed class PoolConfirmTotpEndpoint(UserPools pools) : PoolEndpoint<PoolCodeRequest, PoolRecoveryCodes>
{
    public override void Configure()
    {
        Post(Root + "/totp/confirm");
        About("Turn on the authenticator app", "Checks the first code, turns the second factor on, returns 8 recovery codes once and ends the other sessions." + SignInScope);
    }

    protected override ValueTask<PoolResult<PoolRecoveryCodes>> RunAsync(PoolContext pool, PoolCodeRequest request, CancellationToken cancellationToken) =>
        pools.ConfirmTotpAsync(pool, request, cancellationToken);
}

public sealed class PoolDisableTotpEndpoint(UserPools pools) : PoolEndpoint<PoolCodeRequest, PoolUser>
{
    public override void Configure()
    {
        Post(Root + "/totp/disable");
        About("Turn off the authenticator app", "Needs a code of the app or a recovery code, and a sign-in within the last 15 minutes." + SignInScope);
    }

    protected override ValueTask<PoolResult<PoolUser>> RunAsync(PoolContext pool, PoolCodeRequest request, CancellationToken cancellationToken) =>
        pools.DisableTotpAsync(pool, request, cancellationToken);
}

public sealed class PoolRenewRecoveryCodesEndpoint(UserPools pools) : PoolEndpoint<PoolCodeRequest, PoolRecoveryCodes>
{
    public override void Configure()
    {
        Post(Root + "/totp/recovery-codes");
        About("Replace the recovery codes", "Returns 8 new recovery codes once. The earlier ones stop working. Needs a code and a sign-in within the last 15 minutes." + SignInScope);
    }

    protected override ValueTask<PoolResult<PoolRecoveryCodes>> RunAsync(PoolContext pool, PoolCodeRequest request, CancellationToken cancellationToken) =>
        pools.RenewRecoveryCodesAsync(pool, request, cancellationToken);
}

public sealed class PoolStartPasskeyEndpoint(UserPools pools) : PoolEndpoint<PoolPasskeyStartRequest, PoolPasskeyStart>
{
    public override void Configure()
    {
        Post(Root + "/passkeys/start");
        About("Start to add a passkey", "Returns the publicKey options for navigator.credentials.create. Send rpId for a passkey domain other than the one in the settings. Needs a sign-in within the last 15 minutes." + SignInScope);
    }

    protected override ValueTask<PoolResult<PoolPasskeyStart>> RunAsync(PoolContext pool, PoolPasskeyStartRequest request, CancellationToken cancellationToken) =>
        pools.StartPasskeyAsync(pool, request, cancellationToken);
}

public sealed class PoolFinishPasskeyEndpoint(UserPools pools) : PoolEndpoint<PoolPasskeyRegisterRequest, PoolPasskey>
{
    public override void Configure()
    {
        Post(Root + "/passkeys/finish");
        About("Add a passkey", "Verifies the answer of the browser for the rpId of the start and its origins." + SignInScope);
    }

    protected override ValueTask<PoolResult<PoolPasskey>> RunAsync(PoolContext pool, PoolPasskeyRegisterRequest request, CancellationToken cancellationToken) =>
        pools.FinishPasskeyAsync(pool, request, cancellationToken);
}

public sealed class PoolStartPasskeySignInEndpoint(UserPools pools) : PoolEndpoint<PoolStartRequest, PoolPasskeyStart>
{
    public override void Configure()
    {
        Post(Root + "/passkeys/sign-in/start");
        About("Start a passkey sign-in", "Returns the publicKey options for navigator.credentials.get. It names no user, so it reveals nothing. Send rpId for a passkey domain other than the one in the settings." + SignInScope);
    }

    protected override ValueTask<PoolResult<PoolPasskeyStart>> RunAsync(PoolContext pool, PoolStartRequest request, CancellationToken cancellationToken) =>
        pools.StartPasskeySignInAsync(pool, request, cancellationToken);
}

public sealed class PoolFinishPasskeySignInEndpoint(UserPools pools) : PoolEndpoint<PoolPasskeySignInRequest, PoolSignInResponse>
{
    public override void Configure()
    {
        Post(Root + "/passkeys/sign-in/finish");
        About("Sign in with a passkey", "Verifies the passkey with user verification, which also counts as the second factor." + SignInScope);
    }

    protected override ValueTask<PoolResult<PoolSignInResponse>> RunAsync(PoolContext pool, PoolPasskeySignInRequest request, CancellationToken cancellationToken) =>
        pools.FinishPasskeySignInAsync(pool, request, cancellationToken);
}

public sealed class PoolStartSocialEndpoint(UserPools pools) : PoolEndpoint<PoolSocialStartRequest, PoolSocialStart>
{
    public override void Configure()
    {
        Post(Root + "/social/{provider}/start");
        About("Start a sign-in with a provider", "provider is google or github, with the credentials of this pool. Bind state to the browser with a cookie and compare it when the visitor returns." + SignInScope);
    }

    protected override ValueTask<PoolResult<PoolSocialStart>> RunAsync(PoolContext pool, PoolSocialStartRequest request, CancellationToken cancellationToken) =>
        pools.StartSocialAsync(pool, Value("provider"), request, cancellationToken);
}

public sealed class PoolFinishSocialEndpoint(UserPools pools) : PoolEndpoint<PoolSocialFinishRequest, PoolSignInResponse>
{
    public override void Configure()
    {
        Post(Root + "/social/{provider}/finish");
        About("Finish a sign-in with a provider", "Exchanges the code on the server with PKCE. state works once. An account is linked by email only when both sides verified it." + SignInScope, new UserPoolRoute(Grows: true));
    }

    protected override ValueTask<PoolResult<PoolSignInResponse>> RunAsync(PoolContext pool, PoolSocialFinishRequest request, CancellationToken cancellationToken) =>
        pools.FinishSocialAsync(pool, Value("provider"), request, cancellationToken);
}
