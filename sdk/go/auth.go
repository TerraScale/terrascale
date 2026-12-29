package terrascale

import (
	"context"
	"net/http"
	"unicode"
)

type AuthClient struct {
	t *transport
}

func (c *Client) Auth() *AuthClient {
	return &AuthClient{t: c.t}
}

type SessionOptions struct {
	PersistToken *bool
}

func (o *SessionOptions) persist() bool {
	return o == nil || o.PersistToken == nil || *o.PersistToken
}

func (o *SessionOptions) adopt() bool {
	return o != nil && o.PersistToken != nil && *o.PersistToken
}

type authCodeBody struct {
	Code string `json:"code"`
}

type authNameBody struct {
	Name string `json:"name"`
}

type authTokenBody struct {
	Token string `json:"token"`
}

type authEmailBody struct {
	Email string `json:"email"`
}

func (a *AuthClient) Register(ctx context.Context, in RegisterRequest, opts *SessionOptions) (*AuthResponse, error) {
	out, err := fetchJSON[AuthResponse](ctx, a.t, &call{method: http.MethodPost, path: "/auth/register", json: &in})
	if err != nil {
		return nil, err
	}
	if opts.adopt() {
		a.t.setToken(out.Token)
	}
	return out, nil
}

func (a *AuthClient) adoptLogin(out *LoginResponse, opts *SessionOptions) {
	if !out.IsMfaChallenge() && out.Auth != nil && opts.adopt() {
		a.t.setToken(out.Auth.Token)
	}
}

func (a *AuthClient) Login(ctx context.Context, in LoginRequest, opts *SessionOptions) (*LoginResponse, error) {
	out, err := fetchJSON[LoginResponse](ctx, a.t, &call{method: http.MethodPost, path: "/auth/login", json: &in})
	if err != nil {
		return nil, err
	}
	a.adoptLogin(out, opts)
	return out, nil
}

func (a *AuthClient) Logout(ctx context.Context, opts *SessionOptions) (*LogoutResponse, error) {
	out, err := fetchJSON[LogoutResponse](ctx, a.t, &call{method: http.MethodPost, path: "/auth/logout"})
	if err != nil {
		return nil, err
	}
	if opts.persist() {
		a.t.setToken("")
	}
	return out, nil
}

func (a *AuthClient) LogoutAll(ctx context.Context, opts *SessionOptions) (*SessionsRevokedResponse, error) {
	out, err := fetchJSON[SessionsRevokedResponse](ctx, a.t, &call{method: http.MethodPost, path: "/auth/logout-all"})
	if err != nil {
		return nil, err
	}
	if opts.persist() {
		a.t.setToken("")
	}
	return out, nil
}

func (a *AuthClient) Me(ctx context.Context) (*UserInfo, error) {
	return fetchJSON[UserInfo](ctx, a.t, &call{method: http.MethodGet, path: "/auth/me"})
}

func (a *AuthClient) GetSummary(ctx context.Context) (*AccountSummary, error) {
	return fetchJSON[AccountSummary](ctx, a.t, &call{method: http.MethodGet, path: "/auth/me/summary"})
}

func (a *AuthClient) ListSocialIdentities(ctx context.Context) (*SocialIdentityList, error) {
	return fetchJSON[SocialIdentityList](ctx, a.t, &call{method: http.MethodGet, path: "/auth/social"})
}

func (a *AuthClient) UnlinkSocialIdentity(ctx context.Context, provider SocialProvider) (*SocialIdentityUnlinked, error) {
	path, err := pathOf("auth", "social", string(provider))
	if err != nil {
		return nil, err
	}
	return fetchJSON[SocialIdentityUnlinked](ctx, a.t, &call{method: http.MethodDelete, path: path, idem: true})
}

func (a *AuthClient) UpdateMe(ctx context.Context, in UpdateProfileRequest) (*UserInfo, error) {
	return fetchJSON[UserInfo](ctx, a.t, &call{method: http.MethodPatch, path: "/auth/me", json: &authNameBody{Name: in.Name}})
}

func (a *AuthClient) DeleteMe(ctx context.Context, opts *SessionOptions) (*AccountDeletedResponse, error) {
	return a.deleteMe(ctx, nil, opts)
}

func (a *AuthClient) DeleteMeWithStepUp(ctx context.Context, stepUp AccountStepUp, opts *SessionOptions) (*AccountDeletedResponse, error) {
	return a.deleteMe(ctx, &stepUp, opts)
}

func (a *AuthClient) deleteMe(ctx context.Context, stepUp *AccountStepUp, opts *SessionOptions) (*AccountDeletedResponse, error) {
	request := &call{method: http.MethodDelete, path: "/auth/me"}
	if stepUp != nil {
		request.json = stepUp
	}
	out, err := fetchJSON[AccountDeletedResponse](ctx, a.t, request)
	if err != nil {
		return nil, err
	}
	if opts.persist() {
		a.t.setToken("")
	}
	return out, nil
}

func (a *AuthClient) ChangePassword(ctx context.Context, in ChangePasswordRequest) (*PasswordChangedResponse, error) {
	return fetchJSON[PasswordChangedResponse](ctx, a.t, &call{method: http.MethodPost, path: "/auth/password", json: &in})
}

func (a *AuthClient) VerifyEmail(ctx context.Context, in VerifyEmailRequest) (*EmailVerifiedResponse, error) {
	return fetchJSON[EmailVerifiedResponse](ctx, a.t, &call{method: http.MethodPost, path: "/auth/verify-email", json: &authTokenBody{Token: in.Token}})
}

func (a *AuthClient) ResendVerification(ctx context.Context) (*ResendVerificationResponse, error) {
	return fetchJSON[ResendVerificationResponse](ctx, a.t, &call{method: http.MethodPost, path: "/auth/resend-verification"})
}

func (a *AuthClient) ForgotPassword(ctx context.Context, in ForgotPasswordRequest) (*ForgotPasswordResponse, error) {
	return fetchJSON[ForgotPasswordResponse](ctx, a.t, &call{method: http.MethodPost, path: "/auth/forgot-password", json: &authEmailBody{Email: in.Email}})
}

func (a *AuthClient) ResetPassword(ctx context.Context, in ResetPasswordRequest) (*PasswordResetResponse, error) {
	return fetchJSON[PasswordResetResponse](ctx, a.t, &call{method: http.MethodPost, path: "/auth/reset-password", json: &in})
}

func (a *AuthClient) ListSessions(ctx context.Context) ([]SessionInfo, error) {
	return fetchItems[SessionInfo](ctx, a.t, &call{method: http.MethodGet, path: "/auth/sessions"})
}

func (a *AuthClient) RevokeSession(ctx context.Context, sessionID string) (*DeletedResponse, error) {
	path, err := pathOf("auth", "sessions", sessionID)
	if err != nil {
		return nil, err
	}
	return fetchJSON[DeletedResponse](ctx, a.t, &call{method: http.MethodDelete, path: path, idem: true})
}

func isSafeReturnURL(value string) bool {
	if len(value) == 0 || len(value) > 2048 || value[0] != '/' {
		return false
	}
	if len(value) > 1 && value[1] == '/' {
		return false
	}
	for _, r := range value {
		if r == '\\' || r <= 0x1f || r == 0x7f || unicode.IsControl(r) {
			return false
		}
	}
	return true
}

func (a *AuthClient) SocialStartURL(provider SocialProvider, next string) (string, error) {
	path, err := pathOf("auth", "social", string(provider), "start")
	if err != nil {
		return "", err
	}
	if next != "" && !isSafeReturnURL(next) {
		return "", NewSdkError(KindInvalid, CodeInvalidReturnURL, "next must be a relative path starting with a single '/'.", 0, nil)
	}
	var q queryParams
	q.add("next", next)
	return buildURL(a.t.cfg.root, path, &q), nil
}
