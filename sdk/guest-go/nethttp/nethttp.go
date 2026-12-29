package nethttp

import (
	"bytes"
	"io"
	"net/http"
	"strings"

	ts "github.com/TerraScale/terrascale/sdk/guest-go"
)

func Handler(h http.Handler) ts.HandlerFunc {
	return func(req *ts.Request) *ts.Response {
		if h == nil {
			return ts.JSONError(500, ts.CodeInternal, "nil http.Handler")
		}
		httpReq := toHTTPRequest(req)
		rw := newBufferedResponseWriter()
		h.ServeHTTP(rw, httpReq)
		return rw.toResponse()
	}
}

func Handle(r *ts.Router, method, pattern string, h http.Handler) {
	if r != nil {
		r.Handle(method, pattern, Handler(h))
	}
}

func toHTTPRequest(req *ts.Request) *http.Request {
	method := req.Method
	if method == "" {
		method = http.MethodGet
	}
	target := req.Path
	if target == "" {
		target = "/"
	}
	if req.Query != "" {
		target += "?" + req.Query
	}
	scheme := req.Scheme
	if scheme == "" {
		scheme = "https"
	}
	fullURL := target
	if req.Host != "" {
		fullURL = scheme + "://" + req.Host + target
	}
	var body io.Reader
	if len(req.Body) > 0 {
		body = bytes.NewReader(req.Body)
	}
	hr, err := http.NewRequest(method, fullURL, body)
	if err != nil {
		hr, _ = http.NewRequest(method, "/", body)
	}
	if req.Host != "" {
		hr.Host = req.Host
	}
	if req.IP != "" {
		hr.RemoteAddr = req.IP
	}
	for _, kv := range req.Headers {
		hr.Header.Add(kv[0], kv[1])
	}
	for name, val := range req.Cookies {
		hr.AddCookie(&http.Cookie{Name: name, Value: val})
	}
	for k, v := range req.Params {
		hr.SetPathValue(k, v)
	}
	return hr
}

type bufferedResponseWriter struct {
	header http.Header
	body   bytes.Buffer
	status int
}

func newBufferedResponseWriter() *bufferedResponseWriter {
	return &bufferedResponseWriter{
		header: make(http.Header),
		status: http.StatusOK,
	}
}

func (w *bufferedResponseWriter) Header() http.Header {
	return w.header
}

func (w *bufferedResponseWriter) WriteHeader(statusCode int) {
	w.status = statusCode
}

func (w *bufferedResponseWriter) Write(p []byte) (int, error) {
	return w.body.Write(p)
}

func (w *bufferedResponseWriter) toResponse() *ts.Response {
	resp := &ts.Response{
		Status: w.status,
		Body:   w.body.Bytes(),
	}
	for name, values := range w.header {
		lower := strings.ToLower(name)
		if lower == "set-cookie" || lower == "content-length" {
			continue
		}
		for _, v := range values {
			resp.Headers = append(resp.Headers, ts.Header{lower, v})
		}
	}
	if rawCookies := w.header.Values("Set-Cookie"); len(rawCookies) > 0 {
		parsed := (&http.Response{Header: http.Header{"Set-Cookie": rawCookies}}).Cookies()
		for _, c := range parsed {
			tc := ts.Cookie{
				Name:   c.Name,
				Value:  c.Value,
				Path:   c.Path,
				Domain: c.Domain,
			}
			if c.MaxAge != 0 {
				ma := c.MaxAge
				tc.MaxAge = &ma
			}
			if c.HttpOnly {
				v := true
				tc.HTTPOnly = &v
			}
			if c.Secure {
				v := true
				tc.Secure = &v
			}
			switch c.SameSite {
			case http.SameSiteLaxMode:
				tc.SameSite = "Lax"
			case http.SameSiteStrictMode:
				tc.SameSite = "Strict"
			case http.SameSiteNoneMode:
				tc.SameSite = "None"
			}
			resp.Cookies = append(resp.Cookies, tc)
		}
	}
	return resp
}
