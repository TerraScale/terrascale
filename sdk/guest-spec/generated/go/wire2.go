package wire

import "encoding/json"

type HttpFetchFetchInput struct {
	Op string `json:"op"`
	Url string `json:"url"`
	Method *string `json:"method,omitempty"`
	Headers *[][]string `json:"headers,omitempty"`
	TimeoutMs *int64 `json:"timeoutMs,omitempty"`
	ClientCertificate *string `json:"clientCertificate,omitempty"`
	SecretHeaders *[][]string `json:"secretHeaders,omitempty"`
}

type HttpFetchFetchOutput struct {
	Status int64 `json:"status"`
	Headers [][]string `json:"headers"`
}

type CryptoSignXmlInput struct {
	Op string `json:"op"`
	Certificate string `json:"certificate"`
	ReferenceId string `json:"referenceId"`
	Algorithm string `json:"algorithm"`
}

type CryptoSignXmlOutput struct {
	CertificateNotAfter string `json:"certificateNotAfter"`
}

type CryptoSignInput struct {
	Op string `json:"op"`
	Key string `json:"key"`
	Algorithm string `json:"algorithm"`
}

type CryptoSignOutput struct {
}

type CryptoVerifyInput struct {
	Op string `json:"op"`
	Key string `json:"key"`
	Algorithm string `json:"algorithm"`
	Signature string `json:"signature"`
}

type CryptoVerifyOutput struct {
	Valid bool `json:"valid"`
}

type CryptoCertificateInput struct {
	Op string `json:"op"`
	Certificate string `json:"certificate"`
}

type CryptoCertificateOutput struct {
	Subject string `json:"subject"`
	Issuer string `json:"issuer"`
	SerialNumber string `json:"serialNumber"`
	NotBefore string `json:"notBefore"`
	NotAfter string `json:"notAfter"`
}

type CryptoHashInput struct {
	Op string `json:"op"`
	Algorithm string `json:"algorithm"`
}

type CryptoHashOutput struct {
}

type CryptoHmacInput struct {
	Op string `json:"op"`
	Secret string `json:"secret"`
	Algorithm string `json:"algorithm"`
}

type CryptoHmacOutput struct {
}

type CryptoRandomInput struct {
	Op string `json:"op"`
	Bytes int64 `json:"bytes"`
}

type CryptoRandomOutput struct {
}

type RealtimePublishInput struct {
	Op string `json:"op"`
	Room string `json:"room"`
	Event string `json:"event"`
	Data *json.RawMessage `json:"data,omitempty"`
}

type RealtimePublishOutput struct {
	Delivered string `json:"delivered"`
}

type RealtimePurgeCacheInput struct {
	Op string `json:"op"`
	Tags *[]string `json:"tags,omitempty"`
	Paths *[]string `json:"paths,omitempty"`
}

type RealtimePurgeCacheOutput struct {
	Delivered string `json:"delivered"`
	Purged int64 `json:"purged"`
}

type LogWriteInput struct {
	Op string `json:"op"`
	Level string `json:"level"`
	Message string `json:"message"`
	Fields *json.RawMessage `json:"fields,omitempty"`
}

type LogWriteOutput struct {
	Accepted bool `json:"accepted"`
	Truncated bool `json:"truncated"`
}

type AppCallCallInput struct {
	Op string `json:"op"`
	App string `json:"app"`
	Export string `json:"export"`
	Payload *json.RawMessage `json:"payload,omitempty"`
}

type AppCallCallOutput struct {
	Result json.RawMessage `json:"result"`
}

type AppCallRegistryInput struct {
	Op string `json:"op"`
}

type AppCallRegistryOutputAppsItem struct {
	App string `json:"app"`
	Mount string `json:"mount"`
	Version string `json:"version"`
	Menu []json.RawMessage `json:"menu"`
	Permissions []json.RawMessage `json:"permissions"`
	Tools []json.RawMessage `json:"tools"`
	Untrusted bool `json:"untrusted"`
}

type AppCallRegistryOutput struct {
	Apps []AppCallRegistryOutputAppsItem `json:"apps"`
	Untrusted bool `json:"untrusted"`
	PermissionsNote string `json:"permissionsNote"`
	TrustNote string `json:"trustNote"`
}

type TelemetryCaptureErrorInput struct {
	Op string `json:"op"`
	Message string `json:"message"`
	Type string `json:"type"`
	Level *string `json:"level,omitempty"`
	Stack *string `json:"stack,omitempty"`
	Fingerprint *[]string `json:"fingerprint,omitempty"`
	Tags *json.RawMessage `json:"tags,omitempty"`
	Extra *json.RawMessage `json:"extra,omitempty"`
}

type TelemetryCaptureErrorOutput struct {
	Id string `json:"id"`
}

type TelemetryEventInput struct {
	Op string `json:"op"`
	Name string `json:"name"`
	Properties *json.RawMessage `json:"properties,omitempty"`
}

type TelemetryEventOutput struct {
}

type TelemetryMetricInput struct {
	Op string `json:"op"`
	Name string `json:"name"`
	Kind string `json:"kind"`
	Value float64 `json:"value"`
	Tags *json.RawMessage `json:"tags,omitempty"`
}

type TelemetryMetricOutput struct {
}
