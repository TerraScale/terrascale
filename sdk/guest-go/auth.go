package ts

import "net/url"

type SessionInfo struct {
	User   *User   `json:"user"`
	Tenant *Tenant `json:"tenant"`
}

type FeatureFlag struct {
	Enabled bool `json:"enabled"`
	Value   any  `json:"value,omitempty"`
}

type AuthClient struct{}

var Auth = AuthClient{}

func (AuthClient) Session() (*SessionInfo, error) {
	res, _, err := callHost[SessionInfo](ModuleAuth, withOp("session", nil), nil)
	if err != nil {
		return nil, err
	}
	return &res, nil
}

func (AuthClient) Feature(key string) (*FeatureFlag, error) {
	res, _, err := callHost[FeatureFlag](ModuleAuth, withOp("feature", map[string]any{"key": key}), nil)
	if err != nil {
		return nil, err
	}
	return &res, nil
}

func RequireUser(next HandlerFunc) HandlerFunc {
	return func(req *Request) *Response {
		if !req.IsAuthenticated() {
			return Text(401, "unauthorized")
		}
		return next(req)
	}
}

func SignInURL(page string) string  { return "/_auth/login?page=" + url.QueryEscape(page) }
func SignOutURL(page string) string { return "/_auth/logout?page=" + url.QueryEscape(page) }
