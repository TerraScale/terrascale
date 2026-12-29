package terrascale

import (
	"context"
	"math"
	"net/http"
	"strconv"
	"time"
)

const defaultAppAuthUsersLimit = 50

type AppAuthAdminClient struct {
	t         *transport
	projectID string
	app       string
}

func (c *Client) AppAuth(projectID, app string) *AppAuthAdminClient {
	return &AppAuthAdminClient{t: c.t, projectID: projectID, app: app}
}

func (a *AppAuthAdminClient) ProjectID() string {
	return a.projectID
}

func (a *AppAuthAdminClient) App() string {
	return a.app
}

func (a *AppAuthAdminClient) appPath(rest ...string) (string, error) {
	segments := make([]string, 0, 4+len(rest))
	segments = append(segments, "projects", a.projectID, "apps", a.app)
	segments = append(segments, rest...)
	return pathOf(segments...)
}

func (a *AppAuthAdminClient) clientsPath(rest ...string) (string, error) {
	segments := make([]string, 0, 2+len(rest))
	segments = append(segments, "auth", "clients")
	segments = append(segments, rest...)
	return a.appPath(segments...)
}

func (a *AppAuthAdminClient) usersPath(rest ...string) (string, error) {
	segments := make([]string, 0, 1+len(rest))
	segments = append(segments, "users")
	segments = append(segments, rest...)
	return a.appPath(segments...)
}

func (a *AppAuthAdminClient) ListClients(ctx context.Context) ([]AppAuthClientInfo, error) {
	path, err := a.clientsPath()
	if err != nil {
		return nil, err
	}
	return fetchItems[AppAuthClientInfo](ctx, a.t, &call{method: http.MethodGet, path: path})
}

func (a *AppAuthAdminClient) CreateClient(ctx context.Context, in CreateAppAuthClientRequest) (*AppAuthClientCredentials, error) {
	path, err := a.clientsPath()
	if err != nil {
		return nil, err
	}
	return fetchJSON[AppAuthClientCredentials](ctx, a.t, &call{method: http.MethodPost, path: path, json: &in})
}

func (a *AppAuthAdminClient) GetClient(ctx context.Context, clientID string) (*AppAuthClientInfo, error) {
	path, err := a.clientsPath(clientID)
	if err != nil {
		return nil, err
	}
	return fetchJSON[AppAuthClientInfo](ctx, a.t, &call{method: http.MethodGet, path: path})
}

func (a *AppAuthAdminClient) UpdateClient(ctx context.Context, clientID string, in UpdateAppAuthClientRequest) (*AppAuthClientInfo, error) {
	path, err := a.clientsPath(clientID)
	if err != nil {
		return nil, err
	}
	return fetchJSON[AppAuthClientInfo](ctx, a.t, &call{method: http.MethodPatch, path: path, json: &in})
}

func (a *AppAuthAdminClient) RotateClientSecret(ctx context.Context, clientID string, grace time.Duration) (*AppAuthClientCredentials, error) {
	if grace < 0 {
		return nil, validationError("grace duration must not be negative.")
	}
	path, err := a.clientsPath(clientID, "rotate-secret")
	if err != nil {
		return nil, err
	}
	var body RotateAppAuthClientSecretRequest
	if grace > 0 {
		secs := int(math.Ceil(grace.Seconds()))
		body.GraceSeconds = &secs
	}
	return fetchJSON[AppAuthClientCredentials](ctx, a.t, &call{method: http.MethodPost, path: path, json: &body})
}

func (a *AppAuthAdminClient) DeleteClient(ctx context.Context, clientID string) (*DeletedAppAuthClient, error) {
	path, err := a.clientsPath(clientID)
	if err != nil {
		return nil, err
	}
	return fetchJSON[DeletedAppAuthClient](ctx, a.t, &call{method: http.MethodDelete, path: path, idem: true})
}

func (a *AppAuthAdminClient) ListSigningKeys(ctx context.Context) (*AppAuthSigningKeys, error) {
	path, err := a.appPath("auth", "keys")
	if err != nil {
		return nil, err
	}
	return fetchJSON[AppAuthSigningKeys](ctx, a.t, &call{method: http.MethodGet, path: path})
}

func (a *AppAuthAdminClient) RotateSigningKey(ctx context.Context, retirePrevious bool) (*AppAuthSigningKeys, error) {
	path, err := a.appPath("auth", "keys", "rotate")
	if err != nil {
		return nil, err
	}
	body := &RotateAppAuthSigningKeyRequest{RetirePrevious: retirePrevious}
	return fetchJSON[AppAuthSigningKeys](ctx, a.t, &call{method: http.MethodPost, path: path, json: body})
}

func (a *AppAuthAdminClient) ListUsers(ctx context.Context, opts *PageOptions) (*AppUserPage, error) {
	path, err := a.usersPath()
	if err != nil {
		return nil, err
	}
	limit := defaultAppAuthUsersLimit
	var q queryParams
	if opts != nil {
		if opts.Limit != nil {
			limit = *opts.Limit
		}
		q.add("limit", strconv.Itoa(limit))
		q.add("cursor", opts.Cursor)
	} else {
		q.add("limit", strconv.Itoa(limit))
	}
	return fetchJSON[AppUserPage](ctx, a.t, &call{method: http.MethodGet, path: path, query: &q})
}

func (a *AppAuthAdminClient) GetUser(ctx context.Context, userID string) (*AppUserRecord, error) {
	path, err := a.usersPath(userID)
	if err != nil {
		return nil, err
	}
	return fetchJSON[AppUserRecord](ctx, a.t, &call{method: http.MethodGet, path: path})
}

func (a *AppAuthAdminClient) userAction(ctx context.Context, userID, action string) (*AppUserRecord, error) {
	path, err := a.usersPath(userID, action)
	if err != nil {
		return nil, err
	}
	return fetchJSON[AppUserRecord](ctx, a.t, &call{method: http.MethodPost, path: path})
}

func (a *AppAuthAdminClient) DisableUser(ctx context.Context, userID string) (*AppUserRecord, error) {
	return a.userAction(ctx, userID, "disable")
}

func (a *AppAuthAdminClient) EnableUser(ctx context.Context, userID string) (*AppUserRecord, error) {
	return a.userAction(ctx, userID, "enable")
}

func (a *AppAuthAdminClient) RevokeUserSessions(ctx context.Context, userID string) (*AppUserRecord, error) {
	return a.userAction(ctx, userID, "revoke-sessions")
}

func (a *AppAuthAdminClient) ListUserSessions(ctx context.Context, userID string) (*AppUserSessionList, error) {
	path, err := a.usersPath(userID, "sessions")
	if err != nil {
		return nil, err
	}
	return fetchJSON[AppUserSessionList](ctx, a.t, &call{method: http.MethodGet, path: path})
}

func (a *AppAuthAdminClient) GetUserSession(ctx context.Context, userID, sid string) (*AppUserSession, error) {
	path, err := a.usersPath(userID, "sessions", sid)
	if err != nil {
		return nil, err
	}
	return fetchJSON[AppUserSession](ctx, a.t, &call{method: http.MethodGet, path: path})
}
