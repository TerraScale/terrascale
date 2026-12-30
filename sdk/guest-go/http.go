package ts

import (
	"encoding/json"
	"html"
	"strconv"
	"strings"
)

type Header [2]string

type Cookie struct {
	Name     string `json:"name"`
	Value    string `json:"value"`
	Path     string `json:"path,omitempty"`
	Domain   string `json:"domain,omitempty"`
	MaxAge   *int   `json:"maxAge,omitempty"`
	HTTPOnly *bool  `json:"httpOnly,omitempty"`
	Secure   *bool  `json:"secure,omitempty"`
	SameSite string `json:"sameSite,omitempty"`
}

type UploadedFile struct {
	Field       string `json:"field"`
	FileName    string `json:"fileName"`
	Key         string `json:"key"`
	Bucket      string `json:"bucket"`
	SizeBytes   int64  `json:"sizeBytes"`
	SHA256      string `json:"sha256"`
	ContentType string `json:"contentType"`
}

type User struct {
	ID    string `json:"id"`
	Email string `json:"email,omitempty"`
}

type Tenant struct {
	ID         string `json:"id"`
	ExternalID string `json:"externalId"`
	Slug       string `json:"slug,omitempty"`
}

type InstanceInfo struct {
	ID        string `json:"id"`
	Calls     int64  `json:"calls"`
	StartedAt string `json:"startedAt"`
	Key       string `json:"key,omitempty"`
}

type Request struct {
	ID           string            `json:"id"`
	Method       string            `json:"method"`
	Path         string            `json:"path"`
	Query        string            `json:"query"`
	Headers      []Header          `json:"headers"`
	Cookies      map[string]string `json:"cookies"`
	Host         string            `json:"host"`
	Scheme       string            `json:"scheme"`
	Mount        string            `json:"mount"`
	IP           string            `json:"ip"`
	App          string            `json:"app"`
	Version      string            `json:"version"`
	Tenant       *Tenant           `json:"tenant"`
	User         *User             `json:"user"`
	Instance     *InstanceInfo     `json:"instance,omitempty"`
	Uploads      []UploadedFile    `json:"uploads"`
	Fields       map[string]string `json:"fields"`
	SharedAssets map[string]string `json:"sharedAssets,omitempty"`
	Time         string            `json:"time"`
	Body         []byte            `json:"-"`
	Params       map[string]string `json:"-"`
	Format       byte              `json:"-"`
}

func (r *Request) PathValue(name string) string {
	if r == nil || r.Params == nil {
		return ""
	}
	return r.Params[name]
}

func (r *Request) HeaderGet(name string) string {
	if r == nil {
		return ""
	}
	for _, h := range r.Headers {
		if strings.EqualFold(h[0], name) {
			return h[1]
		}
	}
	return ""
}

func (r *Request) HeaderValues(name string) []string {
	if r == nil {
		return nil
	}
	var out []string
	for _, h := range r.Headers {
		if strings.EqualFold(h[0], name) {
			out = append(out, h[1])
		}
	}
	return out
}

func (r *Request) CookieValue(name string) string {
	if r == nil || r.Cookies == nil {
		return ""
	}
	return r.Cookies[name]
}

func (r *Request) QueryValues() map[string][]string {
	if r == nil || r.Query == "" {
		return map[string][]string{}
	}
	return parseQuery(r.Query)
}

func (r *Request) QueryParam(name string) string {
	vals := r.QueryValues()[name]
	if len(vals) == 0 {
		return ""
	}
	return vals[0]
}

func (r *Request) FormValue(name string) string {
	if r == nil {
		return ""
	}
	if r.Fields != nil {
		if v, ok := r.Fields[name]; ok {
			return v
		}
	}
	if strings.Contains(strings.ToLower(r.HeaderGet("content-type")), "application/x-www-form-urlencoded") {
		vals := parseQuery(string(r.Body))
		if list := vals[name]; len(list) > 0 {
			return list[0]
		}
	}
	return r.QueryParam(name)
}

func parseQuery(raw string) map[string][]string {
	out := make(map[string][]string)
	for raw != "" {
		part := raw
		if i := strings.IndexByte(raw, '&'); i >= 0 {
			part = raw[:i]
			raw = raw[i+1:]
		} else {
			raw = ""
		}
		if part == "" {
			continue
		}
		key, val, _ := strings.Cut(part, "=")
		key = unescapeQuery(key)
		val = unescapeQuery(val)
		out[key] = append(out[key], val)
	}
	return out
}

func unescapeQuery(s string) string {
	if strings.IndexByte(s, '%') < 0 && strings.IndexByte(s, '+') < 0 {
		return s
	}
	buf := make([]byte, 0, len(s))
	for i := 0; i < len(s); i++ {
		switch s[i] {
		case '+':
			buf = append(buf, ' ')
		case '%':
			if i+2 < len(s) {
				hi, ok1 := fromHex(s[i+1])
				lo, ok2 := fromHex(s[i+2])
				if ok1 && ok2 {
					buf = append(buf, (hi<<4)|lo)
					i += 2
					continue
				}
			}
			buf = append(buf, '%')
		default:
			buf = append(buf, s[i])
		}
	}
	return string(buf)
}

func fromHex(c byte) (byte, bool) {
	switch {
	case c >= '0' && c <= '9':
		return c - '0', true
	case c >= 'a' && c <= 'f':
		return c - 'a' + 10, true
	case c >= 'A' && c <= 'F':
		return c - 'A' + 10, true
	default:
		return 0, false
	}
}

func (r *Request) Upload(field string) *UploadedFile {
	if r == nil {
		return nil
	}
	for i := range r.Uploads {
		if r.Uploads[i].Field == field {
			return &r.Uploads[i]
		}
	}
	return nil
}

func (r *Request) JSON(dst any) error {
	if r == nil || len(r.Body) == 0 {
		return &Error{Code: CodeInvalidRequest, Message: "empty request body"}
	}
	if err := json.Unmarshal(r.Body, dst); err != nil {
		return &Error{Code: CodeInvalidRequest, Message: err.Error()}
	}
	return nil
}

func (r *Request) IsAuthenticated() bool {
	return r != nil && r.User != nil && r.User.ID != ""
}

func (r *Request) SharedAsset(bundle, file string) string {
	if r == nil || r.SharedAssets == nil {
		return ""
	}
	base, ok := r.SharedAssets[bundle]
	if !ok || base == "" {
		return ""
	}
	base = strings.TrimRight(base, "/")
	clean := strings.TrimLeft(file, "/")
	if clean == "" {
		return base
	}
	return base + "/" + clean
}

type Response struct {
	Status    int      `json:"status"`
	Headers   []Header `json:"headers,omitempty"`
	Cookies   []Cookie `json:"cookies,omitempty"`
	Directive any      `json:"directive,omitempty"`
	Body      []byte   `json:"-"`
}

func NewResponse(status int) *Response {
	return &Response{Status: status}
}

func (r *Response) SetHeader(name, value string) *Response {
	if r == nil {
		return nil
	}
	for i := range r.Headers {
		if strings.EqualFold(r.Headers[i][0], name) {
			r.Headers[i][1] = value
			return r
		}
	}
	r.Headers = append(r.Headers, Header{name, value})
	return r
}

func (r *Response) AddHeader(name, value string) *Response {
	if r == nil {
		return nil
	}
	r.Headers = append(r.Headers, Header{name, value})
	return r
}

func (r *Response) SetCookie(c Cookie) *Response {
	if r == nil {
		return nil
	}
	r.Cookies = append(r.Cookies, c)
	return r
}

func (r *Response) WithStatus(status int) *Response {
	if r == nil {
		return nil
	}
	r.Status = status
	return r
}

func (r *Response) WithBody(body []byte) *Response {
	if r == nil {
		return nil
	}
	r.Body = body
	return r
}

func Bytes(status int, contentType string, body []byte) *Response {
	resp := &Response{Status: status, Body: body}
	if contentType != "" {
		resp.SetHeader("content-type", contentType)
	}
	return resp
}

func Text(status int, s string) *Response {
	return Bytes(status, "text/plain; charset=utf-8", []byte(s))
}

func HTML(status int, html string) *Response {
	return Bytes(status, "text/html; charset=utf-8", []byte(html))
}

func JSON(status int, v any) *Response {
	b, err := json.Marshal(v)
	if err != nil {
		return JSONError(500, CodeInternal, "failed to encode response")
	}
	return Bytes(status, "application/json; charset=utf-8", b)
}

func JSONError(status int, code string, message string) *Response {
	b, _ := json.Marshal(map[string]any{
		"error": map[string]string{
			"code":    code,
			"message": message,
		},
	})
	return Bytes(status, "application/json; charset=utf-8", b)
}

func ErrorResponse(err error) *Response {
	if err == nil {
		return JSONError(500, CodeInternal, "internal error")
	}
	if e, ok := AsError(err); ok {
		status := HTTPStatusForError(e)
		Log.Error("request error", map[string]any{"code": e.Code, "status": status, "message": e.Message})
		return JSONError(status, e.Code, neutralErrorMessage(status))
	}
	Log.Error("request error", map[string]any{"code": CodeInternal, "status": 500, "message": err.Error()})
	return JSONError(500, CodeInternal, "internal error")
}

func neutralErrorMessage(status int) string {
	switch status {
	case 400:
		return "invalid request"
	case 403:
		return "forbidden"
	case 404:
		return "not found"
	case 409:
		return "conflict"
	case 412:
		return "precondition failed"
	case 429:
		return "too many requests"
	case 502:
		return "bad gateway"
	case 503:
		return "service unavailable"
	case 504:
		return "gateway timeout"
	default:
		return "internal error"
	}
}

func Redirect(status int, location string) *Response {
	if status < 300 || status >= 400 {
		status = 302
	}
	return NewResponse(status).SetHeader("location", location)
}

func NoContent() *Response {
	return NewResponse(204)
}

func Bool(v bool) *bool { return &v }
func Int(v int) *int    { return &v }
func Ptr[T any](v T) *T { return &v }

type HandlerFunc func(*Request) *Response

type Middleware func(HandlerFunc) HandlerFunc

func EscapeHTML(text string) string { return html.EscapeString(text) }

func (r *Response) CachePublic(seconds uint32, tags ...string) *Response {
	r.SetHeader("Cache-Control", "public, s-maxage="+strconv.FormatUint(uint64(seconds), 10))
	if len(tags) > 0 {
		r.SetHeader("X-TS-Cache-Tags", strings.Join(tags, ","))
	}
	return r
}
