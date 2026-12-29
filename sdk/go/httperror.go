package terrascale

import (
	"encoding/json"
	"math"
	"net/http"
	"strconv"
	"strings"
	"time"
)

const maxErrorMessage = 500

func rawString(raw json.RawMessage) string {
	if len(raw) < 2 || raw[0] != '"' {
		return ""
	}
	var s string
	if json.Unmarshal(raw, &s) != nil {
		return ""
	}
	return s
}

func pickRaw(values ...json.RawMessage) string {
	for _, v := range values {
		if s := rawString(v); s != "" {
			return s
		}
	}
	return ""
}

func parseErrorOperation(raw json.RawMessage) *ErrorOperation {
	if firstJSONByte(raw) != '{' {
		return nil
	}
	var op ErrorOperation
	if json.Unmarshal(raw, &op) != nil {
		return nil
	}
	return &op
}

func parseErrorDatabases(raw json.RawMessage) []string {
	if firstJSONByte(raw) != '[' {
		return nil
	}
	var dbs []string
	if json.Unmarshal(raw, &dbs) != nil || len(dbs) == 0 {
		return nil
	}
	return dbs
}

func httpError(resp *http.Response, body []byte) *SdkError {
	status := resp.StatusCode
	var env map[string]json.RawMessage
	isObject := firstJSONByte(body) == '{' && json.Unmarshal(body, &env) == nil
	code := ""
	message := ""
	requestID := ""
	var op *ErrorOperation
	var dbs []string
	if isObject {
		if nested := env["error"]; firstJSONByte(nested) == '{' {
			var inner map[string]json.RawMessage
			if json.Unmarshal(nested, &inner) == nil {
				code = pickRaw(inner["code"], env["code"])
				message = pickRaw(
					inner["message"], inner["error_description"], inner["detail"], inner["title"],
					env["message"], env["error_description"], env["detail"], env["title"],
				)
				requestID = pickRaw(inner["requestId"], env["requestId"])
				op = parseErrorOperation(inner["operation"])
				if op == nil {
					op = parseErrorOperation(env["operation"])
				}
				dbs = parseErrorDatabases(inner["databases"])
				if len(dbs) == 0 {
					dbs = parseErrorDatabases(env["databases"])
				}
			} else {
				code = pickRaw(env["code"])
				message = pickRaw(env["message"], env["error_description"], env["detail"], env["title"])
				requestID = rawString(env["requestId"])
				op = parseErrorOperation(env["operation"])
				dbs = parseErrorDatabases(env["databases"])
			}
		} else {
			code = pickRaw(env["code"], env["error"])
			message = pickRaw(env["message"], env["error_description"], env["detail"], env["title"])
			requestID = rawString(env["requestId"])
			op = parseErrorOperation(env["operation"])
			dbs = parseErrorDatabases(env["databases"])
		}
	}
	if code == "" {
		code = fallbackCode(status)
	}
	if message == "" && !isObject {
		message = plainMessage(resp, body)
	}
	if message == "" {
		message = statusMessage(resp)
	}
	if requestID == "" {
		if values := resp.Header[canonRequestID]; len(values) > 0 {
			requestID = values[0]
		}
	}
	err := NewSdkError(KindHTTP, code, message, status, nil)
	err.RequestID = requestID
	err.Operation = op
	err.Databases = dbs
	if len(body) > 0 {
		err.Body = append([]byte(nil), body...)
	}
	if seconds, ok := retryAfterSeconds(resp.Header.Get(HeaderRetryAfter), time.Now()); ok {
		err.RetryAfterSeconds = seconds
		err.HasRetryAfter = true
	}
	if values := resp.Header[canonRegion]; len(values) > 0 {
		err.Region = strings.TrimSpace(values[0])
	}
	if values := resp.Header[canonFailover]; len(values) > 0 {
		err.Failover = splitRegions(values[0])
	}
	return err
}

func splitRegions(raw string) []string {
	var out []string
	for _, part := range strings.Split(raw, ",") {
		if region := strings.TrimSpace(part); region != "" {
			out = append(out, region)
		}
	}
	return out
}

func fallbackCode(status int) string {
	switch status {
	case 400:
		return CodeBadRequest
	case 401:
		return CodeUnauthorized
	case 402:
		return CodePlanLimitExceeded
	case 403:
		return CodeForbidden
	case 404:
		return CodeNotFound
	case 409:
		return CodeConflict
	case 412:
		return CodePreconditionFailed
	case 413:
		return CodePayloadTooLarge
	case 416:
		return CodeInvalidRange
	case 429:
		return CodeRateLimited
	case 503:
		return CodeServiceUnavailable
	}
	if status >= 500 {
		return CodeServerError
	}
	return CodeHTTPError
}

func retryAfterSeconds(raw string, now time.Time) (int, bool) {
	text := strings.TrimSpace(raw)
	if text == "" {
		return 0, false
	}
	if n, ok := parseDigits(text); ok {
		if n > math.MaxInt32 {
			n = math.MaxInt32
		}
		return int(n), true
	}
	when, err := http.ParseTime(text)
	if err != nil {
		return 0, false
	}
	delta := when.Sub(now)
	if delta <= 0 {
		return 0, true
	}
	seconds := int64(math.Ceil(delta.Seconds()))
	if seconds > math.MaxInt32 {
		seconds = math.MaxInt32
	}
	return int(seconds), true
}

func statusMessage(resp *http.Response) string {
	if text := http.StatusText(resp.StatusCode); text != "" {
		return text
	}
	return "Request failed with status " + strconv.Itoa(resp.StatusCode) + "."
}

func plainMessage(resp *http.Response, body []byte) string {
	trimmed := strings.TrimSpace(string(body))
	if trimmed == "" {
		return ""
	}
	contentType := strings.ToLower(resp.Header.Get("Content-Type"))
	if strings.Contains(contentType, "html") || strings.Contains(contentType, "xml") || strings.HasPrefix(trimmed, "<") {
		summary := htmlTitle(trimmed)
		if summary == "" {
			summary = statusMessage(resp)
		}
		summary = truncateRunes(summary, 200)
		return "Upstream returned an HTML error page (HTTP " + strconv.Itoa(resp.StatusCode) + "): " + summary
	}
	var b strings.Builder
	b.Grow(min(len(trimmed), maxErrorMessage))
	count := 0
	for _, r := range trimmed {
		if count >= maxErrorMessage {
			break
		}
		if (r < 0x20 && r != '\t' && r != '\n' && r != '\r') || r == 0x7f {
			continue
		}
		b.WriteRune(r)
		count++
	}
	return b.String()
}

func htmlTitle(text string) string {
	lower := strings.ToLower(text)
	start := strings.Index(lower, "<title")
	if start < 0 {
		return ""
	}
	open := strings.IndexByte(lower[start:], '>')
	if open < 0 {
		return ""
	}
	begin := start + open + 1
	end := strings.Index(lower[begin:], "</title>")
	if end < 0 {
		return ""
	}
	return strings.Join(strings.Fields(text[begin:begin+end]), " ")
}

func truncateRunes(s string, limit int) string {
	if len(s) <= limit {
		return s
	}
	n := 0
	for i := range s {
		if n == limit {
			return s[:i]
		}
		n++
	}
	return s
}
