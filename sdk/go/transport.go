package terrascale

import (
	"bytes"
	"context"
	"errors"
	"io"
	"net"
	"net/http"
	"sync"
	"sync/atomic"
	"time"
)

const (
	DefaultTimeout               = 30 * time.Second
	NoTimeout      time.Duration = -1
)

const (
	HeaderBookmark       = "X-TerraScale-Bookmark"
	HeaderBookmarkStatus = "X-TerraScale-Bookmark-Status"
	HeaderRequestID      = "X-Request-ID"
	HeaderSignature      = "X-TerraScale-Signature"
	HeaderEvent          = "X-TerraScale-Event"
	HeaderDelivery       = "X-TerraScale-Delivery"
	HeaderSHA256         = "X-TerraScale-Sha256"
	HeaderIfNoneMatch    = "If-None-Match"
	HeaderLastEventID    = "Last-Event-ID"
	HeaderRetryAfter     = "Retry-After"
)

const (
	mediaJSON = "application/json"
	mediaAny  = "*/*"
)

var (
	canonBookmark       = http.CanonicalHeaderKey(HeaderBookmark)
	canonBookmarkStatus = http.CanonicalHeaderKey(HeaderBookmarkStatus)
	canonRequestID      = http.CanonicalHeaderKey(HeaderRequestID)
	canonLastEventID    = http.CanonicalHeaderKey(HeaderLastEventID)
	canonIfNoneMatch    = http.CanonicalHeaderKey(HeaderIfNoneMatch)
	canonSHA256         = http.CanonicalHeaderKey(HeaderSHA256)
	acceptJSONValue     = []string{mediaJSON}
	acceptAnyValue      = []string{mediaAny}
	contentJSONValue    = []string{mediaJSON}
)

var errRequestTimeout = errors.New("terrascale: request timeout")

type RequestOptions struct {
	Headers http.Header
	Timeout time.Duration
}

type requestOptionsKey struct{}

func WithRequestOptions(ctx context.Context, opts RequestOptions) context.Context {
	return context.WithValue(ctx, requestOptionsKey{}, &opts)
}

func requestOptionsFrom(ctx context.Context) *RequestOptions {
	if v, ok := ctx.Value(requestOptionsKey{}).(*RequestOptions); ok {
		return v
	}
	return nil
}

var (
	sharedClientOnce sync.Once
	sharedClient     *http.Client
)

func NewHTTPTransport() *http.Transport {
	dialer := &net.Dialer{Timeout: 30 * time.Second, KeepAlive: 30 * time.Second}
	return &http.Transport{
		Proxy:                 http.ProxyFromEnvironment,
		DialContext:           dialer.DialContext,
		MaxIdleConns:          256,
		MaxIdleConnsPerHost:   128,
		MaxConnsPerHost:       0,
		IdleConnTimeout:       90 * time.Second,
		TLSHandshakeTimeout:   10 * time.Second,
		ExpectContinueTimeout: time.Second,
		ForceAttemptHTTP2:     true,
		DisableCompression:    false,
	}
}

func sharedHTTPClient() *http.Client {
	sharedClientOnce.Do(func() {
		sharedClient = &http.Client{Transport: NewHTTPTransport()}
	})
	return sharedClient
}

type credential struct {
	raw    string
	header []string
}

func newCredential(raw string) *credential {
	if raw == "" {
		return nil
	}
	return &credential{raw: raw, header: []string{"Bearer " + raw}}
}

type transportConfig struct {
	root             string
	client           *http.Client
	headers          http.Header
	headerErr        error
	hasAccept        bool
	hasBookmark      bool
	forwardBookmarks bool
	timeout          time.Duration
}

type transport struct {
	cfg      *transportConfig
	token    atomic.Pointer[credential]
	apiKey   *credential
	bookmark *CausalBookmark
}

func newTransportConfig(root string, client *http.Client, headers http.Header, timeout time.Duration, forward bool) *transportConfig {
	cfg := &transportConfig{
		root:             trimTrailingSlashes(root),
		client:           client,
		forwardBookmarks: forward,
		timeout:          timeout,
	}
	if cfg.client == nil {
		cfg.client = sharedHTTPClient()
	}
	cfg.headers = make(http.Header, len(headers))
	for name, values := range headers {
		if err := checkHeader(name, values); err != nil {
			cfg.headerErr = err
			continue
		}
		canon := http.CanonicalHeaderKey(name)
		cfg.headers[canon] = append([]string(nil), values...)
	}
	_, cfg.hasAccept = cfg.headers["Accept"]
	_, cfg.hasBookmark = cfg.headers[canonBookmark]
	return cfg
}

func newTransport(cfg *transportConfig, token, apiKey, bookmark string) *transport {
	t := &transport{cfg: cfg, apiKey: newCredential(apiKey), bookmark: NewCausalBookmark(bookmark)}
	t.token.Store(newCredential(token))
	return t
}

func (t *transport) tokenValue() string {
	if c := t.token.Load(); c != nil {
		return c.raw
	}
	return ""
}

func (t *transport) setToken(token string) {
	t.token.Store(newCredential(token))
}

func (t *transport) withToken(token string) *transport {
	apiKey := ""
	if t.apiKey != nil {
		apiKey = t.apiKey.raw
	}
	return newTransport(t.cfg, token, apiKey, t.bookmark.Get())
}

func (t *transport) withHeaders(headers http.Header) *transport {
	merged := make(http.Header, len(t.cfg.headers)+len(headers))
	for name, values := range t.cfg.headers {
		merged[name] = values
	}
	for name, values := range headers {
		merged[http.CanonicalHeaderKey(name)] = values
	}
	cfg := newTransportConfig(t.cfg.root, t.cfg.client, merged, t.cfg.timeout, t.cfg.forwardBookmarks)
	if cfg.headerErr == nil {
		cfg.headerErr = t.cfg.headerErr
	}
	apiKey := ""
	if t.apiKey != nil {
		apiKey = t.apiKey.raw
	}
	return newTransport(cfg, t.tokenValue(), apiKey, t.bookmark.Get())
}

type call struct {
	method        string
	path          string
	query         *queryParams
	json          any
	body          io.Reader
	contentLength int64
	contentType   string
	accept        string
	headers       http.Header
	allow         []int
}

type reqCtl struct {
	parent  context.Context
	ctx     context.Context
	cancel  context.CancelCauseFunc
	timer   *time.Timer
	timeout time.Duration
}

func (r *reqCtl) stopTimer() {
	if r.timer != nil {
		r.timer.Stop()
	}
}

func (r *reqCtl) release() {
	r.stopTimer()
	if r.cancel != nil {
		r.cancel(nil)
	}
}

func (r *reqCtl) classify(err error) *SdkError {
	var sdkErr *SdkError
	if errors.As(err, &sdkErr) {
		return sdkErr
	}
	if r.cancel != nil && errors.Is(context.Cause(r.ctx), errRequestTimeout) {
		return timeoutError(r.timeout.String(), err)
	}
	if r.parent.Err() != nil {
		return contextError(r.parent, err)
	}
	return networkError(err)
}

func (t *transport) resolveTimeout(opts *RequestOptions) time.Duration {
	if opts != nil && opts.Timeout != 0 {
		return opts.Timeout
	}
	if t.cfg.timeout != 0 {
		return t.cfg.timeout
	}
	return DefaultTimeout
}

func (t *transport) prepare(ctx context.Context, c *call, accept string) (*http.Request, *reqCtl, error) {
	if ctx == nil {
		ctx = context.Background()
	}
	if err := ctx.Err(); err != nil {
		return nil, nil, contextError(ctx, err)
	}
	if t.cfg.headerErr != nil {
		return nil, nil, t.cfg.headerErr
	}
	opts := requestOptionsFrom(ctx)
	var body io.Reader
	var jsonBody []byte
	if c.json != nil {
		encoded, err := marshalJSON(c.json)
		if err != nil {
			return nil, nil, invalidRequestError("Failed to encode request body: "+err.Error(), err)
		}
		jsonBody = encoded
		body = bytes.NewReader(encoded)
	} else if c.body != nil {
		body = c.body
	}
	ctl := &reqCtl{parent: ctx, ctx: ctx}
	if timeout := t.resolveTimeout(opts); timeout > 0 {
		reqCtx, cancel := context.WithCancelCause(ctx)
		ctl.ctx = reqCtx
		ctl.cancel = cancel
		ctl.timeout = timeout
		ctl.timer = time.AfterFunc(timeout, func() { cancel(errRequestTimeout) })
	}
	req, err := http.NewRequestWithContext(ctl.ctx, c.method, buildURL(t.cfg.root, c.path, c.query), body)
	if err != nil {
		ctl.release()
		return nil, nil, invalidRequestError("Failed to prepare request: "+err.Error(), err)
	}
	if c.body != nil && c.contentLength > 0 {
		req.ContentLength = c.contentLength
	}
	h := make(http.Header, len(t.cfg.headers)+6)
	for name, values := range t.cfg.headers {
		h[name] = values
	}
	if !t.cfg.hasAccept {
		switch accept {
		case mediaJSON:
			h["Accept"] = acceptJSONValue
		case mediaAny:
			h["Accept"] = acceptAnyValue
		default:
			h["Accept"] = []string{accept}
		}
	}
	if cred := t.token.Load(); cred != nil {
		h["Authorization"] = cred.header
	} else if t.apiKey != nil {
		h["Authorization"] = t.apiKey.header
	}
	if t.cfg.forwardBookmarks && !t.cfg.hasBookmark {
		if bm := t.bookmark.Get(); bm != "" {
			h[canonBookmark] = []string{bm}
		}
	}
	if opts != nil {
		for name, values := range opts.Headers {
			if err := checkHeader(name, values); err != nil {
				ctl.release()
				return nil, nil, err
			}
			h[http.CanonicalHeaderKey(name)] = values
		}
	}
	for name, values := range c.headers {
		if err := checkHeader(name, values); err != nil {
			ctl.release()
			return nil, nil, err
		}
		h[http.CanonicalHeaderKey(name)] = values
	}
	if c.accept != "" {
		h["Accept"] = []string{c.accept}
	}
	if jsonBody != nil {
		h["Content-Type"] = contentJSONValue
	} else if c.body != nil {
		ct := c.contentType
		if ct == "" {
			ct = "application/octet-stream"
		}
		h["Content-Type"] = []string{ct}
	}
	req.Header = h
	return req, ctl, nil
}

func (t *transport) send(ctx context.Context, c *call, accept string) (*http.Response, *reqCtl, error) {
	req, ctl, err := t.prepare(ctx, c, accept)
	if err != nil {
		return nil, nil, err
	}
	resp, err := t.cfg.client.Do(req)
	if err != nil {
		sdkErr := ctl.classify(err)
		ctl.release()
		return nil, nil, sdkErr
	}
	if values := resp.Header[canonBookmark]; len(values) > 0 {
		t.bookmark.Observe(values[0])
	}
	return resp, ctl, nil
}

func (t *transport) readBody(resp *http.Response, ctl *reqCtl) (*bytes.Buffer, error) {
	buf, err := readAllPooled(resp.Body, resp.ContentLength)
	resp.Body.Close()
	if err != nil {
		putBuffer(buf)
		return nil, ctl.classify(err)
	}
	return buf, nil
}

func (t *transport) do(ctx context.Context, c *call, out any) error {
	_, _, err := t.doWithHeaders(ctx, c, out)
	return err
}

func (t *transport) doWithHeaders(ctx context.Context, c *call, out any) (http.Header, int, error) {
	resp, ctl, err := t.send(ctx, c, mediaJSON)
	if err != nil {
		return nil, 0, err
	}
	buf, err := t.readBody(resp, ctl)
	ctl.release()
	if err != nil {
		return nil, 0, err
	}
	defer putBuffer(buf)
	if resp.StatusCode < 200 || resp.StatusCode > 299 {
		return nil, resp.StatusCode, httpError(resp, buf.Bytes())
	}
	if err := decodeBody(buf.Bytes(), resp.StatusCode, out); err != nil {
		return nil, resp.StatusCode, err
	}
	return resp.Header, resp.StatusCode, nil
}

type streamBody struct {
	io.ReadCloser
	ctl  *reqCtl
	once sync.Once
}

func (s *streamBody) Read(p []byte) (int, error) {
	n, err := s.ReadCloser.Read(p)
	if err != nil && err != io.EOF {
		return n, s.ctl.classify(err)
	}
	return n, err
}

func (s *streamBody) Close() error {
	err := s.ReadCloser.Close()
	s.once.Do(s.ctl.release)
	return err
}

func (t *transport) stream(ctx context.Context, c *call) (*http.Response, error) {
	accept := c.accept
	if accept == "" {
		accept = mediaAny
	}
	resp, ctl, err := t.send(ctx, c, accept)
	if err != nil {
		return nil, err
	}
	if (resp.StatusCode >= 200 && resp.StatusCode <= 299) || allowed(c.allow, resp.StatusCode) {
		ctl.stopTimer()
		resp.Body = &streamBody{ReadCloser: resp.Body, ctl: ctl}
		return resp, nil
	}
	buf, err := t.readBody(resp, ctl)
	ctl.release()
	if err != nil {
		return nil, err
	}
	defer putBuffer(buf)
	return nil, httpError(resp, buf.Bytes())
}

func allowed(list []int, status int) bool {
	for _, s := range list {
		if s == status {
			return true
		}
	}
	return false
}

func fetchJSON[T any](ctx context.Context, t *transport, c *call) (*T, error) {
	out := new(T)
	if err := t.do(ctx, c, out); err != nil {
		return nil, err
	}
	return out, nil
}

func fetchItems[T any](ctx context.Context, t *transport, c *call) ([]T, error) {
	items, _, err := fetchArrayField[T](ctx, t, c, "items", "an")
	return items, err
}

func checkHeader(name string, values []string) error {
	if name == "" {
		return invalidRequestError("Failed to prepare request: empty header name.", nil)
	}
	for i := 0; i < len(name); i++ {
		if !isTokenByte(name[i]) {
			return invalidRequestError("Failed to prepare request: invalid header name "+name+".", nil)
		}
	}
	for _, v := range values {
		for i := 0; i < len(v); i++ {
			c := v[i]
			if c == '\r' || c == '\n' || c == 0 {
				return invalidRequestError("Failed to prepare request: invalid value for header "+name+".", nil)
			}
		}
	}
	return nil
}

func isTokenByte(c byte) bool {
	switch {
	case 'a' <= c && c <= 'z', 'A' <= c && c <= 'Z', '0' <= c && c <= '9':
		return true
	}
	switch c {
	case '!', '#', '$', '%', '&', '\'', '*', '+', '-', '.', '^', '_', '`', '|', '~':
		return true
	}
	return false
}
