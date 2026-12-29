package terrascale

import (
	"context"
	"fmt"
	"log/slog"
	"net/http"
)

type LoginCodeRequest struct {
	Email string `json:"email"`
}

type LoginCodeRequestedResponse struct {
	Accepted bool   `json:"accepted"`
	Message  string `json:"message"`
}

type VerifyLoginCodeRequest struct {
	Email string `json:"email"`
	Code  string `json:"code"`
}

func (r VerifyLoginCodeRequest) Format(f fmt.State, _ rune) {
	formatRedacted(f, r, "Code")
}

func (r VerifyLoginCodeRequest) LogValue() slog.Value {
	return logRedacted(r, "Code")
}

type MagicLinkRequest struct {
	Email string `json:"email"`
}

type MagicLinkRequestedResponse struct {
	Accepted bool   `json:"accepted"`
	Message  string `json:"message"`
}

type VerifyMagicLinkRequest struct {
	Token string `json:"token"`
}

func (r VerifyMagicLinkRequest) Format(f fmt.State, _ rune) {
	formatRedacted(f, r, "Token")
}

func (r VerifyMagicLinkRequest) LogValue() slog.Value {
	return logRedacted(r, "Token")
}

func (a *AuthClient) RequestLoginCode(ctx context.Context, email string) (*LoginCodeRequestedResponse, error) {
	return fetchJSON[LoginCodeRequestedResponse](ctx, a.t, &call{
		method: http.MethodPost,
		path:   "/auth/login/code",
		json:   &LoginCodeRequest{Email: email},
	})
}

func (a *AuthClient) VerifyLoginCode(ctx context.Context, email, code string, opts *SessionOptions) (*LoginResponse, error) {
	out, err := fetchJSON[LoginResponse](ctx, a.t, &call{
		method: http.MethodPost,
		path:   "/auth/login/code/verify",
		json:   &VerifyLoginCodeRequest{Email: email, Code: code},
	})
	if err != nil {
		return nil, err
	}
	a.adoptLogin(out, opts)
	return out, nil
}

func (a *AuthClient) RequestMagicLink(ctx context.Context, email string) (*MagicLinkRequestedResponse, error) {
	return fetchJSON[MagicLinkRequestedResponse](ctx, a.t, &call{
		method: http.MethodPost,
		path:   "/auth/login/magic",
		json:   &MagicLinkRequest{Email: email},
	})
}

func (a *AuthClient) VerifyMagicLink(ctx context.Context, token string, opts *SessionOptions) (*LoginResponse, error) {
	out, err := fetchJSON[LoginResponse](ctx, a.t, &call{
		method: http.MethodPost,
		path:   "/auth/login/magic/verify",
		json:   &VerifyMagicLinkRequest{Token: token},
	})
	if err != nil {
		return nil, err
	}
	a.adoptLogin(out, opts)
	return out, nil
}
