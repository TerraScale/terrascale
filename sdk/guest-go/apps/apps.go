package apps

import (
	"encoding/json"

	ts "github.com/TerraScale/terrascale/sdk/guest-go"
)

func Call[T any](app, export string, payload any) (T, error) {
	var zero T
	raw, _, err := ts.CallAppRaw(app, export, payload, nil)
	if err != nil {
		return zero, err
	}
	if len(raw) == 0 || string(raw) == "null" {
		return zero, nil
	}
	var out T
	if err := json.Unmarshal(raw, &out); err != nil {
		return zero, &ts.Error{Code: ts.CodeInternal, Message: "failed to decode app call result: " + err.Error()}
	}
	return out, nil
}

func CallWithBody[T any](app, export string, payload any, body []byte) (T, []byte, error) {
	var zero T
	raw, respBody, err := ts.CallAppRaw(app, export, payload, body)
	if err != nil {
		return zero, nil, err
	}
	if len(raw) == 0 || string(raw) == "null" {
		return zero, respBody, nil
	}
	var out T
	if err := json.Unmarshal(raw, &out); err != nil {
		return zero, nil, &ts.Error{Code: ts.CodeInternal, Message: "failed to decode app call result: " + err.Error()}
	}
	return out, respBody, nil
}

func Registry() (*ts.AppRegistryResult, error) {
	return ts.GetAppRegistry()
}
