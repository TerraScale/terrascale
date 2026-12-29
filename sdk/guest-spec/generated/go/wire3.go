package wire

import "encoding/json"

type TelemetrySpanInput struct {
	Op string `json:"op"`
	Name string `json:"name"`
	StartAgoUs int64 `json:"startAgoUs"`
	DurationUs int64 `json:"durationUs"`
	Parent *string `json:"parent,omitempty"`
	Attributes *json.RawMessage `json:"attributes,omitempty"`
}

type TelemetrySpanOutput struct {
	Accepted bool `json:"accepted"`
}

type ExportHandleInputUploadsItem struct {
	Field string `json:"field"`
	FileName string `json:"fileName"`
	Key string `json:"key"`
	Bucket string `json:"bucket"`
	SizeBytes int64 `json:"sizeBytes"`
	Sha256 string `json:"sha256"`
	ContentType string `json:"contentType"`
}

type ExportHandleInputUserValue struct {
	Id string `json:"id"`
	Email *string `json:"email,omitempty"`
}

type ExportHandleInputTenantValue struct {
	Id string `json:"id"`
	ExternalId string `json:"externalId"`
	Slug *string `json:"slug,omitempty"`
}

type ExportHandleInputInstance struct {
	Id string `json:"id"`
	Calls *int64 `json:"calls,omitempty"`
	StartedAt *string `json:"startedAt,omitempty"`
	Key *string `json:"key,omitempty"`
}

type ExportHandleInput struct {
	Id string `json:"id"`
	Method string `json:"method"`
	Path string `json:"path"`
	Query string `json:"query"`
	Headers [][]string `json:"headers"`
	Cookies json.RawMessage `json:"cookies"`
	Host string `json:"host"`
	Scheme string `json:"scheme"`
	Mount string `json:"mount"`
	Ip string `json:"ip"`
	App string `json:"app"`
	Version string `json:"version"`
	Uploads []ExportHandleInputUploadsItem `json:"uploads"`
	Fields json.RawMessage `json:"fields"`
	Time string `json:"time"`
	SharedAssets json.RawMessage `json:"sharedAssets"`
	User *ExportHandleInputUserValue `json:"user,omitempty"`
	Tenant *ExportHandleInputTenantValue `json:"tenant,omitempty"`
	Instance *ExportHandleInputInstance `json:"instance,omitempty"`
}

type ExportHandleOutputCookiesItem struct {
	Name string `json:"name"`
	Value string `json:"value"`
	Path *string `json:"path,omitempty"`
	Domain *string `json:"domain,omitempty"`
	MaxAge *int64 `json:"maxAge,omitempty"`
	HttpOnly *bool `json:"httpOnly,omitempty"`
	Secure *bool `json:"secure,omitempty"`
	SameSite *string `json:"sameSite,omitempty"`
}

type ExportHandleOutput struct {
	Status int64 `json:"status"`
	Headers *[][]string `json:"headers,omitempty"`
	Cookies *[]ExportHandleOutputCookiesItem `json:"cookies,omitempty"`
	Directive *json.RawMessage `json:"directive,omitempty"`
}

type ExportBeforeUploadInputUploadsItem struct {
	Field string `json:"field"`
	FileName string `json:"fileName"`
	Key string `json:"key"`
	Bucket string `json:"bucket"`
	SizeBytes int64 `json:"sizeBytes"`
	Sha256 string `json:"sha256"`
	ContentType string `json:"contentType"`
}

type ExportBeforeUploadInputUserValue struct {
	Id string `json:"id"`
	Email *string `json:"email,omitempty"`
}

type ExportBeforeUploadInputTenantValue struct {
	Id string `json:"id"`
	ExternalId string `json:"externalId"`
	Slug *string `json:"slug,omitempty"`
}

type ExportBeforeUploadInputInstance struct {
	Id string `json:"id"`
	Calls *int64 `json:"calls,omitempty"`
	StartedAt *string `json:"startedAt,omitempty"`
	Key *string `json:"key,omitempty"`
}

type ExportBeforeUploadInput struct {
	Id string `json:"id"`
	Method string `json:"method"`
	Path string `json:"path"`
	Query string `json:"query"`
	Headers [][]string `json:"headers"`
	Cookies json.RawMessage `json:"cookies"`
	Host string `json:"host"`
	Scheme string `json:"scheme"`
	Mount string `json:"mount"`
	Ip string `json:"ip"`
	App string `json:"app"`
	Version string `json:"version"`
	Uploads []ExportBeforeUploadInputUploadsItem `json:"uploads"`
	Fields json.RawMessage `json:"fields"`
	Time string `json:"time"`
	SharedAssets json.RawMessage `json:"sharedAssets"`
	User *ExportBeforeUploadInputUserValue `json:"user,omitempty"`
	Tenant *ExportBeforeUploadInputTenantValue `json:"tenant,omitempty"`
	Instance *ExportBeforeUploadInputInstance `json:"instance,omitempty"`
}

type ExportBeforeUploadOutputCookiesItem struct {
	Name string `json:"name"`
	Value string `json:"value"`
	Path *string `json:"path,omitempty"`
	Domain *string `json:"domain,omitempty"`
	MaxAge *int64 `json:"maxAge,omitempty"`
	HttpOnly *bool `json:"httpOnly,omitempty"`
	Secure *bool `json:"secure,omitempty"`
	SameSite *string `json:"sameSite,omitempty"`
}

type ExportBeforeUploadOutput struct {
	Status int64 `json:"status"`
	Headers *[][]string `json:"headers,omitempty"`
	Cookies *[]ExportBeforeUploadOutputCookiesItem `json:"cookies,omitempty"`
	Directive *json.RawMessage `json:"directive,omitempty"`
}

type ExportOnWsConnectInputUploadsItem struct {
	Field string `json:"field"`
	FileName string `json:"fileName"`
	Key string `json:"key"`
	Bucket string `json:"bucket"`
	SizeBytes int64 `json:"sizeBytes"`
	Sha256 string `json:"sha256"`
	ContentType string `json:"contentType"`
}

type ExportOnWsConnectInputUserValue struct {
	Id string `json:"id"`
	Email *string `json:"email,omitempty"`
}

type ExportOnWsConnectInputTenantValue struct {
	Id string `json:"id"`
	ExternalId string `json:"externalId"`
	Slug *string `json:"slug,omitempty"`
}

type ExportOnWsConnectInputInstance struct {
	Id string `json:"id"`
	Calls *int64 `json:"calls,omitempty"`
	StartedAt *string `json:"startedAt,omitempty"`
	Key *string `json:"key,omitempty"`
}

type ExportOnWsConnectInput struct {
	Id string `json:"id"`
	Method string `json:"method"`
	Path string `json:"path"`
	Query string `json:"query"`
	Headers [][]string `json:"headers"`
	Cookies json.RawMessage `json:"cookies"`
	Host string `json:"host"`
	Scheme string `json:"scheme"`
	Mount string `json:"mount"`
	Ip string `json:"ip"`
	App string `json:"app"`
	Version string `json:"version"`
	Uploads []ExportOnWsConnectInputUploadsItem `json:"uploads"`
	Fields json.RawMessage `json:"fields"`
	Time string `json:"time"`
	SharedAssets json.RawMessage `json:"sharedAssets"`
	User *ExportOnWsConnectInputUserValue `json:"user,omitempty"`
	Tenant *ExportOnWsConnectInputTenantValue `json:"tenant,omitempty"`
	Instance *ExportOnWsConnectInputInstance `json:"instance,omitempty"`
}

type ExportOnWsConnectOutputCookiesItem struct {
	Name string `json:"name"`
	Value string `json:"value"`
	Path *string `json:"path,omitempty"`
	Domain *string `json:"domain,omitempty"`
	MaxAge *int64 `json:"maxAge,omitempty"`
	HttpOnly *bool `json:"httpOnly,omitempty"`
	Secure *bool `json:"secure,omitempty"`
	SameSite *string `json:"sameSite,omitempty"`
}

type ExportOnWsConnectOutput struct {
	Status int64 `json:"status"`
	Headers *[][]string `json:"headers,omitempty"`
	Cookies *[]ExportOnWsConnectOutputCookiesItem `json:"cookies,omitempty"`
	Directive *json.RawMessage `json:"directive,omitempty"`
}

type ExportOnWsMessageInputUserValue struct {
	Id string `json:"id"`
	Email *string `json:"email,omitempty"`
}

type ExportOnWsMessageInputTenantValue struct {
	Id string `json:"id"`
	ExternalId string `json:"externalId"`
	Slug *string `json:"slug,omitempty"`
}

type ExportOnWsMessageInputInstance struct {
	Id string `json:"id"`
	Calls *int64 `json:"calls,omitempty"`
	StartedAt *string `json:"startedAt,omitempty"`
	Key *string `json:"key,omitempty"`
}

type ExportOnWsMessageInput struct {
	Connection string `json:"connection"`
	Rooms []string `json:"rooms"`
	State *json.RawMessage `json:"state,omitempty"`
	Binary bool `json:"binary"`
	User *ExportOnWsMessageInputUserValue `json:"user,omitempty"`
	Tenant *ExportOnWsMessageInputTenantValue `json:"tenant,omitempty"`
	Instance *ExportOnWsMessageInputInstance `json:"instance,omitempty"`
}

type ExportOnWsMessageOutput struct {
	Actions []json.RawMessage `json:"actions"`
	State *json.RawMessage `json:"state,omitempty"`
	Parts *[]int64 `json:"parts,omitempty"`
}

type ExportOnWsCloseInputInstance struct {
	Id string `json:"id"`
	Calls *int64 `json:"calls,omitempty"`
	StartedAt *string `json:"startedAt,omitempty"`
	Key *string `json:"key,omitempty"`
}

type ExportOnWsCloseInput struct {
	Connection string `json:"connection"`
	Rooms []string `json:"rooms"`
	State *json.RawMessage `json:"state,omitempty"`
	Code int64 `json:"code"`
	Instance *ExportOnWsCloseInputInstance `json:"instance,omitempty"`
}

type ExportOnWsCloseOutput struct {
	Actions *[]json.RawMessage `json:"actions,omitempty"`
	State *json.RawMessage `json:"state,omitempty"`
	Parts *[]int64 `json:"parts,omitempty"`
}

type ExportRenderInputChangesItem struct {
	Database string `json:"database"`
	Collection string `json:"collection"`
	Id string `json:"id"`
	Op string `json:"op"`
}

type ExportRenderInputMessage struct {
	Event string `json:"event"`
	Data *json.RawMessage `json:"data,omitempty"`
}

type ExportRenderInputUserValue struct {
	Id string `json:"id"`
	Email *string `json:"email,omitempty"`
}

type ExportRenderInputTenantValue struct {
	Id string `json:"id"`
	ExternalId string `json:"externalId"`
	Slug *string `json:"slug,omitempty"`
}

type ExportRenderInputInstance struct {
	Id string `json:"id"`
	Calls *int64 `json:"calls,omitempty"`
	StartedAt *string `json:"startedAt,omitempty"`
	Key *string `json:"key,omitempty"`
}

type ExportRenderInput struct {
	Event string `json:"event"`
	Changes *[]ExportRenderInputChangesItem `json:"changes,omitempty"`
	Message *ExportRenderInputMessage `json:"message,omitempty"`
	State *json.RawMessage `json:"state,omitempty"`
	Path string `json:"path"`
	Query string `json:"query"`
	Version string `json:"version"`
	User *ExportRenderInputUserValue `json:"user,omitempty"`
	Tenant *ExportRenderInputTenantValue `json:"tenant,omitempty"`
	Instance *ExportRenderInputInstance `json:"instance,omitempty"`
	Room *string `json:"room,omitempty"`
}

type ExportRenderOutput struct {
	Events []json.RawMessage `json:"events"`
	State *json.RawMessage `json:"state,omitempty"`
}

type ExportTransformInputInstance struct {
	Id string `json:"id"`
	Calls *int64 `json:"calls,omitempty"`
	StartedAt *string `json:"startedAt,omitempty"`
	Key *string `json:"key,omitempty"`
}

type ExportTransformInput struct {
	Event string `json:"event"`
	Data string `json:"data"`
	Index int64 `json:"index"`
	State *json.RawMessage `json:"state,omitempty"`
	Instance *ExportTransformInputInstance `json:"instance,omitempty"`
}

type ExportTransformOutput struct {
	Events []json.RawMessage `json:"events"`
	State *json.RawMessage `json:"state,omitempty"`
	Done *bool `json:"done,omitempty"`
}

type ExportOnQueueMessageInputInstance struct {
	Id string `json:"id"`
	Calls *int64 `json:"calls,omitempty"`
	StartedAt *string `json:"startedAt,omitempty"`
	Key *string `json:"key,omitempty"`
}

type ExportOnQueueMessageInputTenantValue struct {
	Id string `json:"id"`
	ExternalId string `json:"externalId"`
	Slug *string `json:"slug,omitempty"`
}

type ExportOnQueueMessageInput struct {
	Queue string `json:"queue"`
	Id string `json:"id"`
	Attempt int64 `json:"attempt"`
	Payload json.RawMessage `json:"payload"`
	Instance *ExportOnQueueMessageInputInstance `json:"instance,omitempty"`
	Tenant *ExportOnQueueMessageInputTenantValue `json:"tenant,omitempty"`
}

type ExportOnQueueMessageOutput struct {
	Ok *bool `json:"ok,omitempty"`
}

type ExportOnJobInputInstance struct {
	Id string `json:"id"`
	Calls *int64 `json:"calls,omitempty"`
	StartedAt *string `json:"startedAt,omitempty"`
	Key *string `json:"key,omitempty"`
}

type ExportOnJobInputTenantValue struct {
	Id string `json:"id"`
	ExternalId string `json:"externalId"`
	Slug *string `json:"slug,omitempty"`
}

type ExportOnJobInput struct {
	Id string `json:"id"`
	Export string `json:"export"`
	Attempt int64 `json:"attempt"`
	Payload json.RawMessage `json:"payload"`
	DueAt string `json:"dueAt"`
	Instance *ExportOnJobInputInstance `json:"instance,omitempty"`
	Tenant *ExportOnJobInputTenantValue `json:"tenant,omitempty"`
}

type ExportOnJobOutput struct {
	Ok *bool `json:"ok,omitempty"`
}

type ExportOnCronInputTenantValue struct {
	Id string `json:"id"`
	ExternalId string `json:"externalId"`
	Slug *string `json:"slug,omitempty"`
}

type ExportOnCronInputInstance struct {
	Id string `json:"id"`
	Calls *int64 `json:"calls,omitempty"`
	StartedAt *string `json:"startedAt,omitempty"`
	Key *string `json:"key,omitempty"`
}

type ExportOnCronInput struct {
	Name string `json:"name"`
	ScheduledAt string `json:"scheduledAt"`
	Attempt int64 `json:"attempt"`
	Tenant *ExportOnCronInputTenantValue `json:"tenant,omitempty"`
	Instance *ExportOnCronInputInstance `json:"instance,omitempty"`
}

type ExportOnCronOutput struct {
	Ok *bool `json:"ok,omitempty"`
}

type ExportOnStartInputTenantValue struct {
	Id string `json:"id"`
	ExternalId string `json:"externalId"`
	Slug *string `json:"slug,omitempty"`
}

type ExportOnStartInputInstance struct {
	Id string `json:"id"`
	Calls *int64 `json:"calls,omitempty"`
	StartedAt *string `json:"startedAt,omitempty"`
	Key *string `json:"key,omitempty"`
}

type ExportOnStartInput struct {
	Tenant *ExportOnStartInputTenantValue `json:"tenant,omitempty"`
	Version string `json:"version"`
	Instance ExportOnStartInputInstance `json:"instance"`
}

type ExportOnStartOutput struct {
	Ok *bool `json:"ok,omitempty"`
}

type ExportOnStopInput struct {
	Reason string `json:"reason"`
}

type ExportOnStopOutput struct {
	Ok *bool `json:"ok,omitempty"`
}

type ExportPaymentQuoteInputUserValue struct {
	Id string `json:"id"`
	Email *string `json:"email,omitempty"`
}

type ExportPaymentQuoteInputTenantValue struct {
	Id string `json:"id"`
	ExternalId string `json:"externalId"`
	Slug *string `json:"slug,omitempty"`
}

type ExportPaymentQuoteInputInstance struct {
	Id string `json:"id"`
	Calls *int64 `json:"calls,omitempty"`
	StartedAt *string `json:"startedAt,omitempty"`
	Key *string `json:"key,omitempty"`
}

type ExportPaymentQuoteInput struct {
	Reference string `json:"reference"`
	Page string `json:"page"`
	User *ExportPaymentQuoteInputUserValue `json:"user,omitempty"`
	Tenant *ExportPaymentQuoteInputTenantValue `json:"tenant,omitempty"`
	Instance *ExportPaymentQuoteInputInstance `json:"instance,omitempty"`
}

type ExportPaymentQuoteOutput struct {
	Reference string `json:"reference"`
	Amount int64 `json:"amount"`
	Currency string `json:"currency"`
	Title string `json:"title"`
	Language *string `json:"language,omitempty"`
	Status *int64 `json:"status,omitempty"`
}

type ExportPaymentConfirmInputInstance struct {
	Id string `json:"id"`
	Calls *int64 `json:"calls,omitempty"`
	StartedAt *string `json:"startedAt,omitempty"`
	Key *string `json:"key,omitempty"`
}

type ExportPaymentConfirmInputTenantValue struct {
	Id string `json:"id"`
	ExternalId string `json:"externalId"`
	Slug *string `json:"slug,omitempty"`
}

type ExportPaymentConfirmInput struct {
	Reference string `json:"reference"`
	Receipt string `json:"receipt"`
	Amount int64 `json:"amount"`
	Currency string `json:"currency"`
	Mode string `json:"mode"`
	UserId string `json:"userId"`
	Page string `json:"page"`
	InvocationId string `json:"invocationId"`
	Instance *ExportPaymentConfirmInputInstance `json:"instance,omitempty"`
	Tenant *ExportPaymentConfirmInputTenantValue `json:"tenant,omitempty"`
}

type ExportPaymentConfirmOutput struct {
	Status int64 `json:"status"`
	Reference *string `json:"reference,omitempty"`
	Receipt *string `json:"receipt,omitempty"`
	Amount *int64 `json:"amount,omitempty"`
	Currency *string `json:"currency,omitempty"`
}

type ExportDescribeManifestInputInstance struct {
	Id string `json:"id"`
	Calls *int64 `json:"calls,omitempty"`
	StartedAt *string `json:"startedAt,omitempty"`
	Key *string `json:"key,omitempty"`
}

type ExportDescribeManifestInput struct {
	Instance *ExportDescribeManifestInputInstance `json:"instance,omitempty"`
}

type ExportDescribeManifestOutput struct {
	Menu *[]json.RawMessage `json:"menu,omitempty"`
	Permissions *[]json.RawMessage `json:"permissions,omitempty"`
	Tools *[]json.RawMessage `json:"tools,omitempty"`
}
