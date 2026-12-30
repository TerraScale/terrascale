package ts

import "encoding/json"

type AppCaller struct {
	App string `json:"app"`
}

type AppCallInput[T any] struct {
	Instance *InstanceInfo `json:"instance,omitempty"`
	Payload  T             `json:"payload"`
	Caller   AppCaller     `json:"caller"`
	User     *User         `json:"user,omitempty"`
	Tenant   *Tenant       `json:"tenant,omitempty"`
	Body     []byte        `json:"-"`
}

type AppRegistryEntry struct {
	Untrusted   bool            `json:"untrusted"`
	App         string          `json:"app"`
	Mount       string          `json:"mount"`
	Version     string          `json:"version"`
	Menu        []MenuItem      `json:"menu,omitempty"`
	Permissions []PermissionDef `json:"permissions,omitempty"`
	Tools       []ToolDef       `json:"tools,omitempty"`
}

type AppRegistryResult struct {
	Untrusted       bool               `json:"untrusted"`
	PermissionsNote string             `json:"permissionsNote"`
	TrustNote       string             `json:"trustNote"`
	Apps            []AppRegistryEntry `json:"apps"`
}

type appCallEnvelope struct {
	Result json.RawMessage `json:"result"`
}

func CallAppRaw(app, export string, payload any, body []byte) (json.RawMessage, []byte, error) {
	fields := map[string]any{
		"app":    app,
		"export": export,
	}
	if payload != nil {
		fields["payload"] = payload
	}
	env, respBody, err := callHost[appCallEnvelope](ModuleAppCall, withOp("call", fields), body)
	if err != nil {
		return nil, nil, err
	}
	return env.Result, respBody, nil
}

func GetAppRegistry() (*AppRegistryResult, error) {
	res, _, err := callHost[AppRegistryResult](ModuleAppCall, withOp("registry", nil), nil)
	if err != nil {
		return nil, err
	}
	return &res, nil
}

func HandleAppCall[T any, R any](fn func(*AppCallInput[T]) (R, error)) int32 {
	return runTypedExport(func(frame Frame) (any, []byte, error) {
		var in AppCallInput[T]
		if err := DecodeMeta(frame, &in); err != nil {
			return nil, nil, err
		}
		in.Body = frame.Body
		res, err := fn(&in)
		if err != nil {
			return nil, nil, err
		}
		return map[string]any{"result": res}, nil, nil
	})
}

func HandleTool[T any, R any](fn func(*AppCallInput[T]) (R, error)) int32 {
	return HandleAppCall(fn)
}

func CallApp[R any](app, export string, payload any) (R, error) {
	var result R
	data, _, err := CallAppRaw(app, export, payload, nil)
	if err != nil {
		return result, err
	}
	err = json.Unmarshal(data, &result)
	return result, err
}
