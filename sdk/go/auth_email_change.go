package terrascale

import (
	"context"
	"fmt"
	"log/slog"
	"net/http"
)

type EmailChangeRequest struct {
	NewEmail string  `json:"newEmail"`
	Password *string `json:"password,omitempty"`
	Code     *string `json:"code,omitempty"`
}

func (r EmailChangeRequest) Format(f fmt.State, _ rune) {
	formatRedacted(f, r, "Password", "Code")
}

func (r EmailChangeRequest) LogValue() slog.Value {
	return logRedacted(r, "Password", "Code")
}

type EmailChangePendingResponse struct {
	Pending   bool   `json:"pending"`
	NewEmail  string `json:"newEmail"`
	ExpiresAt string `json:"expiresAt"`
}

type ConfirmEmailChangeRequest struct {
	Code string `json:"code"`
}

func (r ConfirmEmailChangeRequest) Format(f fmt.State, _ rune) {
	formatRedacted(f, r, "Code")
}

func (r ConfirmEmailChangeRequest) LogValue() slog.Value {
	return logRedacted(r, "Code")
}

type EmailChangedResponse struct {
	Email           string `json:"email"`
	RevokedSessions int    `json:"revokedSessions"`
}

func (a *AuthClient) RequestEmailChange(ctx context.Context, newEmail string, stepUp *AccountStepUp) (*EmailChangePendingResponse, error) {
	body := EmailChangeRequest{NewEmail: newEmail}
	if stepUp != nil {
		body.Password = stepUp.Password
		body.Code = stepUp.Code
	}
	return fetchJSON[EmailChangePendingResponse](ctx, a.t, &call{
		method: http.MethodPost,
		path:   "/auth/email-change",
		json:   &body,
	})
}

func (a *AuthClient) ConfirmEmailChange(ctx context.Context, code string) (*EmailChangedResponse, error) {
	return fetchJSON[EmailChangedResponse](ctx, a.t, &call{
		method: http.MethodPost,
		path:   "/auth/email-change/confirm",
		json:   &ConfirmEmailChangeRequest{Code: code},
	})
}
