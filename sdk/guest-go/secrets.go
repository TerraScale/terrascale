package ts

type secretGetResult struct {
	Value string `json:"value"`
}

type SecretsClient struct{}

var Secrets = SecretsClient{}

func (SecretsClient) Get(name string) (string, error) {
	res, _, err := callHost[secretGetResult](ModuleSecrets, withOp("get", map[string]any{"name": name}), nil)
	if err != nil {
		return "", err
	}
	return res.Value, nil
}
