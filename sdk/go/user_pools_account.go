package terrascale

import "context"

func (p *UserPool) StartEmailSignIn(ctx context.Context, request PoolEmailSignIn) (*PoolEmailSignInStart, error) {
	return poolPost[PoolEmailSignInStart](ctx, p, request, false, "email", "sign-in", "start")
}

func (p *UserPool) FinishEmailSignIn(ctx context.Context, finish PoolEmailSignInFinish) (*PoolSignInResult, error) {
	return poolPost[PoolSignInResult](ctx, p, finish, false, "email", "sign-in", "finish")
}

type poolSessionCount struct {
	Sessions int `json:"sessions"`
}

func (p *UserPool) ListOwnSessions(ctx context.Context, accessToken string) ([]PoolSession, error) {
	out, err := poolPost[poolList[PoolSession]](ctx, p, poolAccess{accessToken}, true, "account", "sessions")
	if err != nil {
		return nil, err
	}
	return out.Items, nil
}

func (p *UserPool) EndOwnSession(ctx context.Context, accessToken, sessionID string) error {
	_, err := poolPost[poolDone](ctx, p, struct {
		AccessToken string `json:"accessToken"`
		SessionID   string `json:"sessionId"`
	}{accessToken, sessionID}, true, "account", "sessions", "end")
	return err
}

func (p *UserPool) SignOutEverywhere(ctx context.Context, accessToken string, keepCurrent bool) (int, error) {
	out, err := poolPost[poolSessionCount](ctx, p, struct {
		AccessToken string `json:"accessToken"`
		KeepCurrent bool   `json:"keepCurrent"`
	}{accessToken, keepCurrent}, false, "account", "sign-out-everywhere")
	if err != nil {
		return 0, err
	}
	return out.Sessions, nil
}

func (p *UserPool) UpdateOwnName(ctx context.Context, accessToken, name string) (*PoolUser, error) {
	return poolPost[PoolUser](ctx, p, struct {
		AccessToken string `json:"accessToken"`
		Name        string `json:"name"`
	}{accessToken, name}, true, "account", "update")
}

func (p *UserPool) ListOwnPasskeys(ctx context.Context, accessToken string) ([]PoolPasskey, error) {
	out, err := poolPost[poolList[PoolPasskey]](ctx, p, poolAccess{accessToken}, true, "account", "passkeys")
	if err != nil {
		return nil, err
	}
	return out.Items, nil
}

func (p *UserPool) DeleteOwnPasskey(ctx context.Context, accessToken, passkeyID string) error {
	_, err := poolPost[poolDone](ctx, p, struct {
		AccessToken string `json:"accessToken"`
		PasskeyID   string `json:"passkeyId"`
	}{accessToken, passkeyID}, false, "account", "passkeys", "delete")
	return err
}

func (p *UserPool) ExportOwnAccount(ctx context.Context, accessToken string) (*PoolAccountExport, error) {
	var all *PoolAccountExport
	cursor := ""
	for {
		page, err := poolPost[PoolAccountExport](ctx, p, struct {
			AccessToken  string `json:"accessToken"`
			EventsCursor string `json:"eventsCursor,omitempty"`
		}{accessToken, cursor}, false, "account", "export")
		if err != nil {
			return nil, err
		}
		if all == nil {
			all = page
		} else {
			all.Events = append(all.Events, page.Events...)
		}
		if page.NextEventsCursor == "" {
			all.NextEventsCursor = ""
			return all, nil
		}
		cursor = page.NextEventsCursor
	}
}
