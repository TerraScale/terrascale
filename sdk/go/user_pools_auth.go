package terrascale

import (
	"context"
	"net/http"
)

type poolAccess struct {
	AccessToken string `json:"accessToken"`
}

type poolCode struct {
	AccessToken string `json:"accessToken"`
	Code        string `json:"code"`
}

type poolIdentifier struct {
	Identifier string          `json:"identifier"`
	Client     *PoolClientInfo `json:"client,omitempty"`
}

type poolStart struct {
	Client *PoolClientInfo `json:"client,omitempty"`
	RPID   string          `json:"rpId,omitempty"`
}

type poolRefresh struct {
	RefreshToken string          `json:"refreshToken"`
	Client       *PoolClientInfo `json:"client,omitempty"`
}

func poolPost[T any](ctx context.Context, p *UserPool, body any, repeatable bool, segments ...string) (*T, error) {
	return poolCall[T](ctx, p, http.MethodPost, body, repeatable, nil, segments...)
}

func (p *UserPool) SignUp(ctx context.Context, request PoolSignUp) (*PoolSignUpResult, error) {
	return poolPost[PoolSignUpResult](ctx, p, request, false, "sign-up")
}

func (p *UserPool) SignIn(ctx context.Context, request PoolSignIn) (*PoolSignInResult, error) {
	return poolPost[PoolSignInResult](ctx, p, request, false, "sign-in")
}

func (p *UserPool) SignInWithMFA(ctx context.Context, request PoolMFASignIn) (*PoolSignInResult, error) {
	return poolPost[PoolSignInResult](ctx, p, request, false, "sign-in", "mfa")
}

func (p *UserPool) SignOut(ctx context.Context, refreshToken string) error {
	_, err := poolPost[poolDone](ctx, p, poolRefresh{RefreshToken: refreshToken}, true, "sign-out")
	return err
}

func (p *UserPool) RefreshSession(ctx context.Context, refreshToken string, client *PoolClientInfo) (*PoolSessionTokens, error) {
	return poolPost[PoolSessionTokens](ctx, p, poolRefresh{RefreshToken: refreshToken, Client: client}, true, "sessions", "refresh")
}

func (p *UserPool) VerifySession(ctx context.Context, accessToken string) (*PoolVerifiedSession, error) {
	return poolPost[PoolVerifiedSession](ctx, p, poolAccess{accessToken}, true, "sessions", "verify")
}

func (p *UserPool) ChangePassword(ctx context.Context, change PoolPasswordChange) (*PoolSignInResult, error) {
	return poolPost[PoolSignInResult](ctx, p, change, false, "password", "change")
}

type poolDelivery struct {
	Delivery *PoolDelivery `json:"delivery"`
}

func (p *UserPool) startMail(ctx context.Context, identifier string, client *PoolClientInfo, segments ...string) (*PoolDelivery, error) {
	out, err := poolPost[poolDelivery](ctx, p, poolIdentifier{identifier, client}, false, segments...)
	if err != nil {
		return nil, err
	}
	return out.Delivery, nil
}

func (p *UserPool) StartPasswordReset(ctx context.Context, identifier string, client *PoolClientInfo) (*PoolDelivery, error) {
	return p.startMail(ctx, identifier, client, "password", "forgot")
}

func (p *UserPool) ResetPassword(ctx context.Context, reset PoolPasswordReset) (*PoolUser, error) {
	return poolPost[PoolUser](ctx, p, reset, false, "password", "reset")
}

func (p *UserPool) StartEmailVerification(ctx context.Context, identifier string, client *PoolClientInfo) (*PoolDelivery, error) {
	return p.startMail(ctx, identifier, client, "email", "verification")
}

func (p *UserPool) VerifyEmail(ctx context.Context, verification PoolEmailVerification) (*PoolUser, error) {
	return poolPost[PoolUser](ctx, p, verification, false, "email", "verify")
}

func (p *UserPool) StartTOTP(ctx context.Context, accessToken string) (*PoolTOTPSetup, error) {
	return poolPost[PoolTOTPSetup](ctx, p, poolAccess{accessToken}, false, "totp", "start")
}

type poolRecovery struct {
	RecoveryCodes []string `json:"recoveryCodes"`
}

func (p *UserPool) recoveryCodes(ctx context.Context, accessToken, code, action string) ([]string, error) {
	out, err := poolPost[poolRecovery](ctx, p, poolCode{accessToken, code}, false, "totp", action)
	if err != nil {
		return nil, err
	}
	return out.RecoveryCodes, nil
}

func (p *UserPool) ConfirmTOTP(ctx context.Context, accessToken, code string) ([]string, error) {
	return p.recoveryCodes(ctx, accessToken, code, "confirm")
}

func (p *UserPool) RenewRecoveryCodes(ctx context.Context, accessToken, code string) ([]string, error) {
	return p.recoveryCodes(ctx, accessToken, code, "recovery-codes")
}

func (p *UserPool) DisableTOTP(ctx context.Context, accessToken, code string) (*PoolUser, error) {
	return poolPost[PoolUser](ctx, p, poolCode{accessToken, code}, false, "totp", "disable")
}

func (p *UserPool) StartPasskey(ctx context.Context, accessToken string) (*PoolPasskeyCeremony, error) {
	return p.StartPasskeyOn(ctx, accessToken, "")
}

func (p *UserPool) StartPasskeyOn(ctx context.Context, accessToken, rpID string) (*PoolPasskeyCeremony, error) {
	return poolPost[PoolPasskeyCeremony](ctx, p, struct {
		AccessToken string `json:"accessToken"`
		RPID        string `json:"rpId,omitempty"`
	}{accessToken, rpID}, false, "passkeys", "start")
}

func (p *UserPool) FinishPasskey(ctx context.Context, registration PoolPasskeyRegistration) (*PoolPasskey, error) {
	return poolPost[PoolPasskey](ctx, p, registration, false, "passkeys", "finish")
}

func (p *UserPool) StartPasskeySignIn(ctx context.Context, client *PoolClientInfo) (*PoolPasskeyCeremony, error) {
	return p.StartPasskeySignInOn(ctx, "", client)
}

func (p *UserPool) StartPasskeySignInOn(ctx context.Context, rpID string, client *PoolClientInfo) (*PoolPasskeyCeremony, error) {
	return poolPost[PoolPasskeyCeremony](ctx, p, poolStart{client, rpID}, false, "passkeys", "sign-in", "start")
}

func (p *UserPool) FinishPasskeySignIn(ctx context.Context, assertion PoolPasskeyAssertion) (*PoolSignInResult, error) {
	return poolPost[PoolSignInResult](ctx, p, assertion, false, "passkeys", "sign-in", "finish")
}

func (p *UserPool) StartSocialSignIn(ctx context.Context, provider, redirectURI string, client *PoolClientInfo) (*PoolSocialStart, error) {
	return poolPost[PoolSocialStart](ctx, p, struct {
		RedirectURI string          `json:"redirectUri"`
		Client      *PoolClientInfo `json:"client,omitempty"`
	}{redirectURI, client}, false, "social", provider, "start")
}

func (p *UserPool) FinishSocialSignIn(ctx context.Context, provider string, finish PoolSocialFinish) (*PoolSignInResult, error) {
	return poolPost[PoolSignInResult](ctx, p, finish, false, "social", provider, "finish")
}
