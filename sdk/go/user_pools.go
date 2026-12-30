package terrascale

import (
	"context"
	"net/http"
	"strconv"
	"strings"
)

const (
	CodeUserPoolNotFound      = "user_pool_not_found"
	CodeEmailTaken            = "email_taken"
	CodeUsernameTaken         = "username_taken"
	CodeUserIDTaken           = "user_id_taken"
	CodeWeakPassword          = "weak_password"
	CodeWrongPassword         = "wrong_password"
	CodeEmailNotVerified      = "email_not_verified"
	CodeAccountProofRequired  = "account_proof_required"
	CodeSignInLocked          = "sign_in_locked"
	CodeSignUpDisabled        = "sign_up_disabled"
	CodeInvalidSession        = "invalid_session"
	CodeInvalidCode           = "invalid_code"
	CodeInvalidPasskey        = "invalid_passkey"
	CodeLastSignInMethod      = "last_sign_in_method"
	CodeEmailSignInDisabled   = "email_sign_in_disabled"
	CodePasskeyDomainNotFound = "passkey_domain_not_found"
)

const MaxPoolImportUsers = 500

type UserPoolsClient struct {
	t         *transport
	projectID string
}

type UserPool struct {
	t         *transport
	projectID string
	name      string
}

func (c *Client) UserPools(projectID string) *UserPoolsClient {
	return &UserPoolsClient{t: c.t, projectID: projectID}
}

func (c *Client) UserPool(projectID, name string) *UserPool {
	return &UserPool{t: c.t, projectID: projectID, name: name}
}

func (c *UserPoolsClient) Pool(name string) *UserPool {
	return &UserPool{t: c.t, projectID: c.projectID, name: name}
}

func (c *UserPoolsClient) List(ctx context.Context) ([]UserPoolInfo, error) {
	path, err := pathOf("projects", c.projectID, "user-pools")
	if err != nil {
		return nil, err
	}
	out, err := fetchJSON[struct {
		Items []UserPoolInfo `json:"items"`
	}](ctx, c.t, &call{method: http.MethodGet, path: path})
	if err != nil {
		return nil, err
	}
	return out.Items, nil
}

func (p *UserPool) Name() string {
	return p.name
}

func poolCall[T any](ctx context.Context, p *UserPool, method string, body any, repeatable bool, query *queryParams, segments ...string) (*T, error) {
	path, err := pathOf(append([]string{"projects", p.projectID, "user-pools", p.name}, segments...)...)
	if err != nil {
		return nil, err
	}
	return fetchJSON[T](ctx, p.t, &call{method: method, path: path, query: query, json: body, idem: repeatable})
}

type poolList[T any] struct {
	Items []T `json:"items"`
}

func poolItems[T any](ctx context.Context, p *UserPool, segments ...string) ([]T, error) {
	out, err := poolCall[poolList[T]](ctx, p, http.MethodGet, nil, true, nil, segments...)
	if err != nil {
		return nil, err
	}
	return out.Items, nil
}

type poolDone struct{}

func (p *UserPool) Save(ctx context.Context, opts SaveUserPoolOptions) (*UserPoolInfo, error) {
	var query queryParams
	query.add("regions", strings.Join(opts.Regions, ","))
	return poolCall[UserPoolInfo](ctx, p, http.MethodPut, opts, true, &query)
}

func (p *UserPool) Get(ctx context.Context) (*UserPoolInfo, error) {
	return poolCall[UserPoolInfo](ctx, p, http.MethodGet, nil, true, nil)
}

func (p *UserPool) Delete(ctx context.Context, confirmName string) error {
	var query queryParams
	query.add("confirm", confirmName)
	_, err := poolCall[poolDone](ctx, p, http.MethodDelete, nil, false, &query)
	return err
}

func (p *UserPool) RotateKeys(ctx context.Context) ([]PoolPublicKey, error) {
	out, err := poolCall[poolKeys](ctx, p, http.MethodPost, struct{}{}, false, nil, "keys", "rotate")
	if err != nil {
		return nil, err
	}
	return out.Keys, nil
}

type poolKeys struct {
	Keys []PoolPublicKey `json:"keys"`
}

func (p *UserPool) PublicKeys(ctx context.Context) ([]PoolPublicKey, error) {
	out, err := poolCall[poolKeys](ctx, p, http.MethodGet, nil, true, nil, "jwks")
	if err != nil {
		return nil, err
	}
	return out.Keys, nil
}

func (p *UserPool) ListPasskeyDomains(ctx context.Context, limit int, cursor string) (*PoolPasskeyDomainPage, error) {
	var query queryParams
	query.add("cursor", cursor)
	addPoolLimit(&query, limit)
	return poolCall[PoolPasskeyDomainPage](ctx, p, http.MethodGet, nil, true, &query, "passkey-domains")
}

func (p *UserPool) SavePasskeyDomain(ctx context.Context, domain UserPoolPasskeySettings) (*UserPoolPasskeySettings, error) {
	return poolCall[UserPoolPasskeySettings](ctx, p, http.MethodPut, domain, true, nil, "passkey-domains", domain.RPID)
}

func (p *UserPool) DeletePasskeyDomain(ctx context.Context, rpID string) error {
	_, err := poolCall[poolDone](ctx, p, http.MethodDelete, nil, false, nil, "passkey-domains", rpID)
	return err
}

func (p *UserPool) ListUsers(ctx context.Context, opts PoolUserListOptions) (*PoolUserPage, error) {
	var query queryParams
	query.add("cursor", opts.Cursor)
	query.add("tenantId", opts.TenantID)
	addPoolLimit(&query, opts.Limit)
	return poolCall[PoolUserPage](ctx, p, http.MethodGet, nil, true, &query, "users")
}

func (p *UserPool) FindUserByEmail(ctx context.Context, email string) (*PoolUser, error) {
	return p.findUser(ctx, "email", email)
}

func (p *UserPool) FindUserByUsername(ctx context.Context, username string) (*PoolUser, error) {
	return p.findUser(ctx, "username", username)
}

func (p *UserPool) findUser(ctx context.Context, field, value string) (*PoolUser, error) {
	if strings.TrimSpace(value) == "" {
		return nil, validationError(field + " must not be empty")
	}
	var query queryParams
	query.add(field, value)
	page, err := poolCall[PoolUserPage](ctx, p, http.MethodGet, nil, true, &query, "users")
	if err != nil {
		return nil, err
	}
	if len(page.Items) == 0 {
		return nil, NewSdkError(KindHTTP, CodeUserNotFound, "This user pool has no such user.", http.StatusNotFound, nil)
	}
	return &page.Items[0], nil
}

func (p *UserPool) CreateUser(ctx context.Context, user CreatePoolUser) (*PoolUser, error) {
	return poolCall[PoolUser](ctx, p, http.MethodPost, user, false, nil, "users")
}

func (p *UserPool) GetUser(ctx context.Context, userID string) (*PoolUser, error) {
	return poolCall[PoolUser](ctx, p, http.MethodGet, nil, true, nil, "users", userID)
}

func (p *UserPool) UpdateUser(ctx context.Context, userID string, changes UpdatePoolUser) (*PoolUser, error) {
	return poolCall[PoolUser](ctx, p, http.MethodPatch, changes, false, nil, "users", userID)
}

func (p *UserPool) MarkEmailVerified(ctx context.Context, userID string) (*PoolUser, error) {
	verified := true
	return p.UpdateUser(ctx, userID, UpdatePoolUser{EmailVerified: &verified})
}

func (p *UserPool) DisableUser(ctx context.Context, userID string) (*PoolUser, error) {
	return poolCall[PoolUser](ctx, p, http.MethodPost, struct{}{}, true, nil, "users", userID, "disable")
}

func (p *UserPool) EnableUser(ctx context.Context, userID string) (*PoolUser, error) {
	return poolCall[PoolUser](ctx, p, http.MethodPost, struct{}{}, true, nil, "users", userID, "enable")
}

func (p *UserPool) DeleteUser(ctx context.Context, userID string) error {
	_, err := poolCall[poolDone](ctx, p, http.MethodDelete, nil, false, nil, "users", userID)
	return err
}

func (p *UserPool) ListSessions(ctx context.Context, userID string) ([]PoolSession, error) {
	return poolItems[PoolSession](ctx, p, "users", userID, "sessions")
}

func (p *UserPool) RevokeSession(ctx context.Context, sessionID string) error {
	_, err := poolCall[poolDone](ctx, p, http.MethodDelete, nil, true, nil, "sessions", sessionID)
	return err
}

func (p *UserPool) RevokeUserSessions(ctx context.Context, userID string) (int, error) {
	out, err := poolCall[struct {
		Sessions int `json:"sessions"`
	}](ctx, p, http.MethodDelete, nil, true, nil, "users", userID, "sessions")
	if err != nil {
		return 0, err
	}
	return out.Sessions, nil
}

func (p *UserPool) RemoveUserTOTP(ctx context.Context, userID string) (*PoolUser, error) {
	return poolCall[PoolUser](ctx, p, http.MethodDelete, nil, true, nil, "users", userID, "totp")
}

func (p *UserPool) ListPasskeys(ctx context.Context, userID string) ([]PoolPasskey, error) {
	return poolItems[PoolPasskey](ctx, p, "users", userID, "passkeys")
}

func (p *UserPool) DeletePasskey(ctx context.Context, userID, passkeyID string) error {
	_, err := poolCall[poolDone](ctx, p, http.MethodDelete, nil, false, nil, "users", userID, "passkeys", passkeyID)
	return err
}

func (p *UserPool) ListTenantLinks(ctx context.Context, userID string) ([]PoolTenantLink, error) {
	return poolItems[PoolTenantLink](ctx, p, "users", userID, "tenants")
}

func (p *UserPool) LinkTenant(ctx context.Context, userID, tenantID, role string) (*PoolTenantLink, error) {
	return poolCall[PoolTenantLink](ctx, p, http.MethodPut, struct {
		Role string `json:"role,omitempty"`
	}{role}, true, nil, "users", userID, "tenants", tenantID)
}

func (p *UserPool) UnlinkTenant(ctx context.Context, userID, tenantID string) error {
	_, err := poolCall[poolDone](ctx, p, http.MethodDelete, nil, false, nil, "users", userID, "tenants", tenantID)
	return err
}

func (p *UserPool) Events(ctx context.Context, opts PoolEventOptions) (*PoolEventPage, error) {
	var query queryParams
	query.add("userId", opts.UserID)
	query.add("cursor", opts.Cursor)
	addPoolLimit(&query, opts.Limit)
	return poolCall[PoolEventPage](ctx, p, http.MethodGet, nil, true, &query, "events")
}

func (p *UserPool) Export(ctx context.Context, opts PoolExportOptions) (*PoolExportPage, error) {
	var query queryParams
	query.add("cursor", opts.Cursor)
	addPoolLimit(&query, opts.Limit)
	segments := []string{"export"}
	if opts.IncludeSecrets {
		segments = append(segments, "secrets")
	}
	return poolCall[PoolExportPage](ctx, p, http.MethodGet, nil, true, &query, segments...)
}

func (p *UserPool) Import(ctx context.Context, users []PoolImportUser, opts PoolImportOptions) (*PoolImportResult, error) {
	total := &PoolImportResult{Rows: make([]PoolImportRow, 0, len(users))}
	for start := 0; start < len(users); start += MaxPoolImportUsers {
		end := min(start+MaxPoolImportUsers, len(users))
		part, err := poolCall[PoolImportResult](ctx, p, http.MethodPost, struct {
			Users             []PoolImportUser `json:"users"`
			UpdateExisting    bool             `json:"updateExisting"`
			ReplaceUnverified bool             `json:"replaceUnverified"`
		}{users[start:end], opts.UpdateExisting, opts.ReplaceUnverified}, true, nil, "import")
		if err != nil {
			return total, err
		}
		total.Created += part.Created
		total.Updated += part.Updated
		total.Unchanged += part.Unchanged
		total.Failed += part.Failed
		for _, row := range part.Rows {
			row.Index += start
			total.Rows = append(total.Rows, row)
		}
	}
	return total, nil
}

func (p *UserPool) Revocations(ctx context.Context, after *int64, waitSeconds int) (*PoolRevocationPage, error) {
	var query queryParams
	if after != nil {
		query.add("after", strconv.FormatInt(*after, 10))
	}
	if waitSeconds > 0 {
		query.addInt("waitSeconds", &waitSeconds)
	}
	return poolCall[PoolRevocationPage](ctx, p, http.MethodGet, nil, true, &query, "revocations")
}

func addPoolLimit(query *queryParams, limit int) {
	if limit > 0 {
		query.addInt("limit", &limit)
	}
}
