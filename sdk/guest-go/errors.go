package ts

import (
	"encoding/json"
	"errors"
)

const (
	CodeInvalidRequest     = "invalid_request"
	CodeNotFound           = "not_found"
	CodeConflict           = "conflict"
	CodePreconditionFailed = "precondition_failed"
	CodeForbidden          = "forbidden"
	CodeLimitExceeded      = "limit_exceeded"
	CodeQuotaExceeded      = "quota_exceeded"
	CodeUnavailable        = "unavailable"
	CodeWrongRegion        = "wrong_region"
	CodeTimeout            = "timeout"
	CodeBlockedAddress     = "blocked_address"
	CodeUpstreamFailed     = "upstream_failed"
	CodeInternal           = "internal"
)

type Error struct {
	Code      string `json:"code"`
	Message   string `json:"message"`
	Retryable bool   `json:"retryable"`
}

func (e *Error) Error() string {
	if e == nil {
		return ""
	}
	if e.Message == "" {
		return e.Code
	}
	return e.Code + ": " + e.Message
}

func formatPanic(rec any) string {
	switch v := rec.(type) {
	case string:
		return "panic: " + v
	case error:
		return "panic: " + v.Error()
	default:
		return "panic"
	}
}

func AsError(err error) (*Error, bool) {
	if err == nil {
		return nil, false
	}
	var target *Error
	if errors.As(err, &target) {
		return target, true
	}
	return nil, false
}

func ErrorCode(err error) string {
	if e, ok := AsError(err); ok {
		return e.Code
	}
	return ""
}

func IsCode(err error, code string) bool {
	e, ok := AsError(err)
	return ok && e.Code == code
}

func IsInvalidRequest(err error) bool     { return IsCode(err, CodeInvalidRequest) }
func IsNotFound(err error) bool           { return IsCode(err, CodeNotFound) }
func IsConflict(err error) bool           { return IsCode(err, CodeConflict) }
func IsPreconditionFailed(err error) bool { return IsCode(err, CodePreconditionFailed) }
func IsForbidden(err error) bool          { return IsCode(err, CodeForbidden) }
func IsLimitExceeded(err error) bool      { return IsCode(err, CodeLimitExceeded) }
func IsQuotaExceeded(err error) bool      { return IsCode(err, CodeQuotaExceeded) }
func IsUnavailable(err error) bool        { return IsCode(err, CodeUnavailable) }
func IsWrongRegion(err error) bool        { return IsCode(err, CodeWrongRegion) }
func IsTimeout(err error) bool            { return IsCode(err, CodeTimeout) }
func IsBlockedAddress(err error) bool     { return IsCode(err, CodeBlockedAddress) }
func IsUpstreamFailed(err error) bool     { return IsCode(err, CodeUpstreamFailed) }
func IsInternal(err error) bool           { return IsCode(err, CodeInternal) }

func IsRetryable(err error) bool {
	e, ok := AsError(err)
	return ok && e.Retryable
}

func HTTPStatusForError(err error) int {
	switch ErrorCode(err) {
	case CodeInvalidRequest:
		return 400
	case CodeForbidden:
		return 403
	case CodeNotFound:
		return 404
	case CodeConflict, CodeWrongRegion:
		return 409
	case CodePreconditionFailed:
		return 412
	case CodeLimitExceeded, CodeQuotaExceeded:
		return 429
	case CodeBlockedAddress:
		return 403
	case CodeUpstreamFailed:
		return 502
	case CodeUnavailable:
		return 503
	case CodeTimeout:
		return 504
	default:
		return 500
	}
}

type hostEnvelope struct {
	OK     bool   `json:"ok"`
	Result any    `json:"result"`
	Error  *Error `json:"error"`
}

func callHostInto(module string, meta any, body []byte, result any) ([]byte, error) {
	if module == ModuleDB && traceDatabase.Load() {
		fields, _ := meta.(map[string]any)
		op, _ := fields["op"].(string)
		defer Telemetry.Span("db." + op)()
	}
	reqFrame, err := EncodeFrame(WireFormat(), meta, body)
	if err != nil {
		return nil, &Error{Code: CodeInvalidRequest, Message: err.Error()}
	}
	respBytes, err := invokeHostModule(module, reqFrame)
	if err != nil {
		return nil, err
	}
	respFrame, err := ReadFrame(respBytes)
	if err != nil {
		return nil, &Error{Code: CodeInternal, Message: "invalid host response frame: " + err.Error()}
	}
	env := hostEnvelope{Result: result}
	if err := DecodeMeta(respFrame, &env); err != nil {
		return nil, &Error{Code: CodeInternal, Message: "failed to decode host result: " + err.Error()}
	}
	if !env.OK {
		if env.Error != nil {
			return nil, env.Error
		}
		return nil, &Error{Code: CodeInternal, Message: "host call failed"}
	}
	return respFrame.Body, nil
}

func callHostRaw(module string, meta any, body []byte) (json.RawMessage, []byte, error) {
	raw, respBody, err := callHost[json.RawMessage](module, meta, body)
	if err == nil && len(raw) == 0 {
		raw = json.RawMessage("null")
	}
	return raw, respBody, err
}

func callHost[T any](module string, meta any, body []byte) (T, []byte, error) {
	var out, zero T
	respBody, err := callHostInto(module, meta, body, &out)
	if err != nil {
		return zero, nil, err
	}
	return out, respBody, nil
}

func callHostPtr[T any](module string, meta any, body []byte) (*T, []byte, error) {
	return callHost[*T](module, meta, body)
}

func withOp(op string, fields map[string]any) map[string]any {
	if fields == nil {
		return map[string]any{"op": op}
	}
	out := make(map[string]any, len(fields)+1)
	for k, v := range fields {
		out[k] = v
	}
	out["op"] = op
	return out
}

func CallHostRaw(module string, meta any, body []byte) (json.RawMessage, []byte, error) {
	return callHostRaw(module, meta, body)
}
