package terrascale

import (
	"bytes"
	"context"
	"encoding/json"
	"net/http"
)

const oauthFormContentType = "application/x-www-form-urlencoded"

type OAuthClientsClient struct {
	t *transport
}

func (c *Client) OAuthClients() *OAuthClientsClient {
	return &OAuthClientsClient{t: c.t}
}

func oauthAppendStrings(b []byte, values []string) []byte {
	b = append(b, '[')
	for i, v := range values {
		if i > 0 {
			b = append(b, ',')
		}
		b = appendJSONString(b, v)
	}
	return append(b, ']')
}

func oauthAppendForm(b []byte, name, value string) []byte {
	if value == "" {
		return b
	}
	if len(b) > 0 {
		b = append(b, '&')
	}
	b = appendQueryEscape(b, name)
	b = append(b, '=')
	return appendQueryEscape(b, value)
}

func oauthClientsPath(projectID string, rest ...string) (string, error) {
	segments := make([]string, 0, 4+len(rest))
	segments = append(segments, "projects", projectID, "oauth", "clients")
	segments = append(segments, rest...)
	return pathOf(segments...)
}

func oauthCreateBody(in *CreateOAuthClientRequest) json.RawMessage {
	size := 48 + len(in.Name)
	for _, u := range in.RedirectURIs {
		size += len(u) + 3
	}
	if in.Scopes != nil {
		size += len(*in.Scopes) + 12
	}
	b := make([]byte, 0, size+32)
	b = append(b, `{"name":`...)
	b = appendJSONString(b, in.Name)
	b = append(b, `,"redirectUris":`...)
	b = oauthAppendStrings(b, in.RedirectURIs)
	if in.Scopes != nil {
		b = append(b, `,"scopes":`...)
		b = appendJSONString(b, *in.Scopes)
	}
	if in.IsPublic != nil {
		if *in.IsPublic {
			b = append(b, `,"isPublic":true`...)
		} else {
			b = append(b, `,"isPublic":false`...)
		}
	}
	return append(b, '}')
}

func oauthUpdateBody(in *UpdateOAuthClientRequest) json.RawMessage {
	size := 32
	if in.Name != nil {
		size += len(*in.Name) + 10
	}
	for _, u := range in.RedirectURIs {
		size += len(u) + 3
	}
	b := make([]byte, 0, size)
	b = append(b, '{')
	if in.Name != nil {
		b = append(b, `"name":`...)
		b = appendJSONString(b, *in.Name)
	}
	if in.RedirectURIs != nil {
		if len(b) > 1 {
			b = append(b, ',')
		}
		b = append(b, `"redirectUris":`...)
		b = oauthAppendStrings(b, in.RedirectURIs)
	}
	return append(b, '}')
}

func (o *OAuthClientsClient) Create(ctx context.Context, projectID string, in CreateOAuthClientRequest) (*CreatedOAuthClientResponse, error) {
	path, err := oauthClientsPath(projectID)
	if err != nil {
		return nil, err
	}
	return fetchJSON[CreatedOAuthClientResponse](ctx, o.t, &call{method: http.MethodPost, path: path, json: oauthCreateBody(&in)})
}

func (o *OAuthClientsClient) List(ctx context.Context, projectID string, opts *PageOptions) ([]OAuthClientInfo, error) {
	path, err := oauthClientsPath(projectID)
	if err != nil {
		return nil, err
	}
	var q queryParams
	opts.apply(&q)
	return fetchItems[OAuthClientInfo](ctx, o.t, &call{method: http.MethodGet, path: path, query: &q})
}

func (o *OAuthClientsClient) ListPage(ctx context.Context, projectID string, opts *PageOptions) (*Page[OAuthClientInfo], error) {
	path, err := oauthClientsPath(projectID)
	if err != nil {
		return nil, err
	}
	var q queryParams
	opts.apply(&q)
	return fetchPage[OAuthClientInfo](ctx, o.t, &call{method: http.MethodGet, path: path, query: &q}, "items")
}

func (o *OAuthClientsClient) Update(ctx context.Context, projectID, clientID string, in UpdateOAuthClientRequest) (*OAuthClientInfo, error) {
	path, err := oauthClientsPath(projectID, clientID)
	if err != nil {
		return nil, err
	}
	return fetchJSON[OAuthClientInfo](ctx, o.t, &call{method: http.MethodPatch, path: path, json: oauthUpdateBody(&in)})
}

func (o *OAuthClientsClient) RotateSecret(ctx context.Context, projectID, clientID string) (*CreatedOAuthClientResponse, error) {
	path, err := oauthClientsPath(projectID, clientID, "rotate-secret")
	if err != nil {
		return nil, err
	}
	return fetchJSON[CreatedOAuthClientResponse](ctx, o.t, &call{method: http.MethodPost, path: path})
}

func (o *OAuthClientsClient) Delete(ctx context.Context, projectID, clientID string) (*DeletedResponse, error) {
	path, err := oauthClientsPath(projectID, clientID)
	if err != nil {
		return nil, err
	}
	return fetchJSON[DeletedResponse](ctx, o.t, &call{method: http.MethodDelete, path: path, idem: true})
}

func (o *OAuthClientsClient) postForm(ctx context.Context, path string, form []byte, out any) error {
	return o.t.do(ctx, &call{
		method:        http.MethodPost,
		path:          path,
		body:          bytes.NewReader(form),
		contentLength: int64(len(form)),
		contentType:   oauthFormContentType,
	}, out)
}

func (o *OAuthClientsClient) ExchangeCode(ctx context.Context, in ExchangeCodeRequest) (*OAuthTokenResponse, error) {
	b := make([]byte, 0, 96+len(in.Code)+len(in.RedirectURI)*2+len(in.CodeVerifier)+len(in.ClientID)+len(in.ClientSecret))
	b = oauthAppendForm(b, "grant_type", "authorization_code")
	b = oauthAppendForm(b, "code", in.Code)
	b = oauthAppendForm(b, "redirect_uri", in.RedirectURI)
	b = oauthAppendForm(b, "code_verifier", in.CodeVerifier)
	b = oauthAppendForm(b, "client_id", in.ClientID)
	b = oauthAppendForm(b, "client_secret", in.ClientSecret)
	out := new(OAuthTokenResponse)
	if err := o.postForm(ctx, "/oauth/token", b, out); err != nil {
		return nil, err
	}
	return out, nil
}

func (o *OAuthClientsClient) RefreshToken(ctx context.Context, in RefreshTokenRequest) (*OAuthTokenResponse, error) {
	b := make([]byte, 0, 80+len(in.RefreshToken)+len(in.Scope)*2+len(in.ClientID)+len(in.ClientSecret))
	b = oauthAppendForm(b, "grant_type", "refresh_token")
	b = oauthAppendForm(b, "refresh_token", in.RefreshToken)
	b = oauthAppendForm(b, "scope", in.Scope)
	b = oauthAppendForm(b, "client_id", in.ClientID)
	b = oauthAppendForm(b, "client_secret", in.ClientSecret)
	out := new(OAuthTokenResponse)
	if err := o.postForm(ctx, "/oauth/token", b, out); err != nil {
		return nil, err
	}
	return out, nil
}

func (o *OAuthClientsClient) RevokeToken(ctx context.Context, in RevokeTokenRequest) (*OAuthRevokeResponse, error) {
	b := make([]byte, 0, 72+len(in.Token)+len(in.TokenTypeHint)+len(in.ClientID)+len(in.ClientSecret))
	b = oauthAppendForm(b, "token", in.Token)
	b = oauthAppendForm(b, "token_type_hint", string(in.TokenTypeHint))
	b = oauthAppendForm(b, "client_id", in.ClientID)
	b = oauthAppendForm(b, "client_secret", in.ClientSecret)
	out := new(OAuthRevokeResponse)
	if err := o.postForm(ctx, "/oauth/revoke", b, out); err != nil {
		return nil, err
	}
	return out, nil
}

func (o *OAuthClientsClient) GetUserInfo(ctx context.Context, accessToken string) (*OidcUserInfo, error) {
	c := &call{method: http.MethodGet, path: "/oauth/userinfo"}
	if accessToken != "" {
		c.headers = http.Header{"Authorization": {"Bearer " + accessToken}}
	}
	return fetchJSON[OidcUserInfo](ctx, o.t, c)
}
