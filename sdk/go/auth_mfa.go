package terrascale

import (
	"context"
	"fmt"
	"log/slog"
	"net/http"
)

type MfaRecoveryCodes struct {
	RecoveryCodes []string `json:"recoveryCodes"`
}

func (r MfaRecoveryCodes) Format(f fmt.State, _ rune) { formatRedacted(f, r, "RecoveryCodes") }
func (r MfaRecoveryCodes) LogValue() slog.Value       { return logRedacted(r, "RecoveryCodes") }

type mfaDisableBody struct {
	Password *string `json:"password"`
	Code     string  `json:"code"`
}

type mfaChallengeBody struct {
	ChallengeToken string `json:"challengeToken"`
	Code           string `json:"code"`
}

func (a *AuthClient) CompleteMfaChallenge(ctx context.Context, in MfaChallengeInput, opts *SessionOptions) (*AuthResponse, error) {
	body := &mfaChallengeBody{ChallengeToken: in.ChallengeToken, Code: in.Code}
	out, err := fetchJSON[AuthResponse](ctx, a.t, &call{method: http.MethodPost, path: "/auth/mfa/challenge", json: body})
	if err != nil {
		return nil, err
	}
	if opts.adopt() {
		a.t.setToken(out.Token)
	}
	return out, nil
}

func (a *AuthClient) GetMfaStatus(ctx context.Context) (*MfaStatus, error) {
	return fetchJSON[MfaStatus](ctx, a.t, &call{method: http.MethodGet, path: "/auth/mfa"})
}

func (a *AuthClient) SetupMfa(ctx context.Context) (*MfaSetup, error) {
	return fetchJSON[MfaSetup](ctx, a.t, &call{method: http.MethodPost, path: "/auth/mfa/setup"})
}

func (a *AuthClient) ConfirmMfa(ctx context.Context, code string) (*MfaConfirmation, error) {
	return fetchJSON[MfaConfirmation](ctx, a.t, &call{method: http.MethodPost, path: "/auth/mfa/confirm", json: &authCodeBody{Code: code}})
}

func (a *AuthClient) DisableMfa(ctx context.Context, in MfaDisableInput) (*MfaDisabled, error) {
	body := &mfaDisableBody{Password: in.Password, Code: in.Code}
	return fetchJSON[MfaDisabled](ctx, a.t, &call{method: http.MethodPost, path: "/auth/mfa/disable", json: body})
}

func (a *AuthClient) RegenerateMfaRecoveryCodes(ctx context.Context, in MfaDisableInput) (*MfaRecoveryCodes, error) {
	body := &mfaDisableBody{Password: in.Password, Code: in.Code}
	return fetchJSON[MfaRecoveryCodes](ctx, a.t, &call{method: http.MethodPost, path: "/auth/mfa/recovery-codes", json: body})
}

func (a *AuthClient) GetStepUpRequirements(ctx context.Context) (*AccountStepUpRequirements, error) {
	return fetchJSON[AccountStepUpRequirements](ctx, a.t, &call{method: http.MethodGet, path: "/auth/me/step-up"})
}

func (a *AuthClient) ExportAccountDataWithStepUp(ctx context.Context, stepUp AccountStepUp) (*AccountExport, error) {
	return fetchJSON[AccountExport](ctx, a.t, &call{method: http.MethodPost, path: "/auth/me/export", json: &stepUp})
}

func (a *AuthClient) ExportAccountData(ctx context.Context) (*AccountExport, error) {
	return fetchJSON[AccountExport](ctx, a.t, &call{method: http.MethodGet, path: "/auth/me/export"})
}
