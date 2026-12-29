package terrascale

import (
	"context"
	"net/http"
)

type findAccountsBody struct {
	Accounts []string `json:"accounts"`
}

func (a *AuthClient) FindAccounts(ctx context.Context, accounts []string) ([]UserInfo, error) {
	if accounts == nil {
		return nil, validationError("accounts must not be nil.")
	}
	return fetchItems[UserInfo](ctx, a.t, &call{
		method: http.MethodPost,
		path:   "/auth/accounts/find",
		json:   &findAccountsBody{Accounts: accounts},
	})
}
