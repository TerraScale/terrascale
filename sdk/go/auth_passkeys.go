package terrascale

import (
	"context"
	"fmt"
	"log/slog"
	"net/http"
)

type PasskeyDescriptor struct {
	ID         string   `json:"id"`
	Type       string   `json:"type"`
	Transports []string `json:"transports,omitempty"`
}

type PasskeyLoginOptionsRequest struct {
	Email *string `json:"email,omitempty"`
}

type PasskeyLoginOptionsResponse struct {
	ChallengeID      string              `json:"challengeId"`
	Challenge        string              `json:"challenge"`
	RPID             string              `json:"rpId"`
	TimeoutMs        int                 `json:"timeoutMs"`
	UserVerification string              `json:"userVerification"`
	AllowCredentials []PasskeyDescriptor `json:"allowCredentials"`
}

type PasskeyLoginVerifyRequest struct {
	ChallengeID       string  `json:"challengeId"`
	CredentialID      string  `json:"credentialId"`
	ClientDataJSON    string  `json:"clientDataJson"`
	AuthenticatorData string  `json:"authenticatorData"`
	Signature         string  `json:"signature"`
	UserHandle        *string `json:"userHandle,omitempty"`
}

func (r PasskeyLoginVerifyRequest) Format(f fmt.State, _ rune) {
	formatRedacted(f, r, "ChallengeID", "Signature")
}

func (r PasskeyLoginVerifyRequest) LogValue() slog.Value {
	return logRedacted(r, "ChallengeID", "Signature")
}

type PasskeyInfo struct {
	ID         string `json:"id"`
	Name       string `json:"name"`
	CreatedAt  string `json:"createdAt"`
	LastUsedAt string `json:"lastUsedAt,omitempty"`
}

type PasskeyRPInfo struct {
	ID   string `json:"id"`
	Name string `json:"name"`
}

type PasskeyUserEntity struct {
	ID          string `json:"id"`
	Name        string `json:"name"`
	DisplayName string `json:"displayName"`
}

type PasskeyCredParam struct {
	Type string `json:"type"`
	Alg  int    `json:"alg"`
}

type PasskeyRegisterOptionsResponse struct {
	ChallengeID        string              `json:"challengeId"`
	Challenge          string              `json:"challenge"`
	RP                 PasskeyRPInfo       `json:"rp"`
	User               PasskeyUserEntity   `json:"user"`
	PubKeyCredParams   []PasskeyCredParam  `json:"pubKeyCredParams"`
	ExcludeCredentials []PasskeyDescriptor `json:"excludeCredentials"`
	TimeoutMs          int                 `json:"timeoutMs"`
	Attestation        string              `json:"attestation"`
}

type PasskeyRegisterVerifyRequest struct {
	ChallengeID       string   `json:"challengeId"`
	Name              *string  `json:"name,omitempty"`
	CredentialID      string   `json:"credentialId"`
	ClientDataJSON    string   `json:"clientDataJson"`
	AttestationObject string   `json:"attestationObject"`
	Transports        []string `json:"transports,omitempty"`
}

func (r PasskeyRegisterVerifyRequest) Format(f fmt.State, _ rune) {
	formatRedacted(f, r, "ChallengeID")
}

func (r PasskeyRegisterVerifyRequest) LogValue() slog.Value {
	return logRedacted(r, "ChallengeID")
}

type RenamePasskeyRequest struct {
	Name string `json:"name"`
}

type PasskeyDeletedResponse struct {
	Deleted bool `json:"deleted"`
}

func (a *AuthClient) BeginPasskeyLogin(ctx context.Context, email *string) (*PasskeyLoginOptionsResponse, error) {
	return fetchJSON[PasskeyLoginOptionsResponse](ctx, a.t, &call{
		method: http.MethodPost,
		path:   "/auth/passkeys/login/options",
		json:   &PasskeyLoginOptionsRequest{Email: email},
	})
}

func (a *AuthClient) CompletePasskeyLogin(ctx context.Context, in PasskeyLoginVerifyRequest, opts *SessionOptions) (*LoginResponse, error) {
	out, err := fetchJSON[LoginResponse](ctx, a.t, &call{
		method: http.MethodPost,
		path:   "/auth/passkeys/login/verify",
		json:   &in,
	})
	if err != nil {
		return nil, err
	}
	a.adoptLogin(out, opts)
	return out, nil
}

func (a *AuthClient) ListPasskeys(ctx context.Context) ([]PasskeyInfo, error) {
	return fetchItems[PasskeyInfo](ctx, a.t, &call{
		method: http.MethodGet,
		path:   "/auth/passkeys",
	})
}

func (a *AuthClient) BeginPasskeyRegister(ctx context.Context, stepUp *AccountStepUp) (*PasskeyRegisterOptionsResponse, error) {
	var body AccountStepUp
	if stepUp != nil {
		body = *stepUp
	}
	return fetchJSON[PasskeyRegisterOptionsResponse](ctx, a.t, &call{
		method: http.MethodPost,
		path:   "/auth/passkeys/register/options",
		json:   &body,
	})
}

func (a *AuthClient) CompletePasskeyRegister(ctx context.Context, in PasskeyRegisterVerifyRequest) (*PasskeyInfo, error) {
	return fetchJSON[PasskeyInfo](ctx, a.t, &call{
		method: http.MethodPost,
		path:   "/auth/passkeys/register/verify",
		json:   &in,
	})
}

func (a *AuthClient) RenamePasskey(ctx context.Context, id, name string) (*PasskeyInfo, error) {
	path, err := pathOf("auth", "passkeys", id)
	if err != nil {
		return nil, err
	}
	return fetchJSON[PasskeyInfo](ctx, a.t, &call{
		method: http.MethodPatch,
		path:   path,
		json:   &RenamePasskeyRequest{Name: name},
	})
}

func (a *AuthClient) DeletePasskey(ctx context.Context, id string) (*PasskeyDeletedResponse, error) {
	path, err := pathOf("auth", "passkeys", id)
	if err != nil {
		return nil, err
	}
	return fetchJSON[PasskeyDeletedResponse](ctx, a.t, &call{
		method: http.MethodDelete,
		path:   path,
		idem:   true,
	})
}
