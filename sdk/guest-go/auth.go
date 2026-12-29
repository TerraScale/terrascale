package ts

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
