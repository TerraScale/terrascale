package wire

import "encoding/json"

type ExportHandleToolInputCaller struct {
	App string `json:"app"`
}

type ExportHandleToolInputUserValue struct {
	Id string `json:"id"`
	Email *string `json:"email,omitempty"`
}

type ExportHandleToolInputTenantValue struct {
	Id string `json:"id"`
	ExternalId string `json:"externalId"`
	Slug *string `json:"slug,omitempty"`
}

type ExportHandleToolInputInstance struct {
	Id string `json:"id"`
	Calls *int64 `json:"calls,omitempty"`
	StartedAt *string `json:"startedAt,omitempty"`
	Key *string `json:"key,omitempty"`
}

type ExportHandleToolInput struct {
	Payload json.RawMessage `json:"payload"`
	Caller ExportHandleToolInputCaller `json:"caller"`
	User *ExportHandleToolInputUserValue `json:"user,omitempty"`
	Tenant *ExportHandleToolInputTenantValue `json:"tenant,omitempty"`
	Instance *ExportHandleToolInputInstance `json:"instance,omitempty"`
}

type ExportHandleToolOutput struct {
	Result json.RawMessage `json:"result"`
}
