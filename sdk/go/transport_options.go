package terrascale

import (
	"bytes"
	"context"
	"errors"
	"io"
	"net"
	"net/http"
	"net/url"
	"strings"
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
	HeaderAffinity       = "X-TerraScale-Affinity"
	HeaderRegion         = "X-TerraScale-Region"
	HeaderFailover       = "X-TerraScale-Failover"
	HeaderLiveStream     = "X-TerraScale-Live-Stream"
)

const (
	mediaJSON    = "application/json"
	mediaAny     = "*/*"
	maxErrorBody = 1 << 20
)

var (
	canonBookmark       = http.CanonicalHeaderKey(HeaderBookmark)
	canonBookmarkStatus = http.CanonicalHeaderKey(HeaderBookmarkStatus)
	canonRequestID      = http.CanonicalHeaderKey(HeaderRequestID)
	canonLastEventID    = http.CanonicalHeaderKey(HeaderLastEventID)
	canonIfNoneMatch    = http.CanonicalHeaderKey(HeaderIfNoneMatch)
	canonSHA256         = http.CanonicalHeaderKey(HeaderSHA256)
	canonAffinity       = http.CanonicalHeaderKey(HeaderAffinity)
	canonRegion         = http.CanonicalHeaderKey(HeaderRegion)
	canonFailover       = http.CanonicalHeaderKey(HeaderFailover)
	canonLiveStream     = http.CanonicalHeaderKey(HeaderLiveStream)
	acceptJSONValue     = []string{mediaJSON}
	acceptAnyValue      = []string{mediaAny}
	contentJSONValue    = []string{mediaJSON}
)

type RequestOptions struct {
	Headers         http.Header
	Timeout         time.Duration
	ProgressTimeout time.Duration
	MaxAttempts     int
	CacheMode       ReadCacheMode
}

type requestOptionsKey struct{}

func WithRequestOptions(ctx context.Context, opts RequestOptions) context.Context {
	return context.WithValue(ctx, requestOptionsKey{}, &opts)
}

func withNoStoreCache(ctx context.Context) context.Context {
	if ctx == nil {
		ctx = context.Background()
	}
	var opts RequestOptions
	if existing := requestOptionsFrom(ctx); existing != nil {
		opts = *existing
	}
	opts.CacheMode = ReadCacheNoStore
	return WithRequestOptions(ctx, opts)
}

func requestOptionsFrom(ctx context.Context) *RequestOptions {
	if ctx == nil {
		return nil
	}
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
	return newHTTPTransportWithOptions(0, 0)
}

func newHTTPTransportWithOptions(connectTimeout, connMaxLifetime time.Duration) *http.Transport {
	dialTimeout := 30 * time.Second
	if connectTimeout > 0 {
		dialTimeout = connectTimeout
	}
	tlsTimeout := 10 * time.Second
	if connectTimeout > 0 && connectTimeout < tlsTimeout {
		tlsTimeout = connectTimeout
	}
	idleTimeout := 90 * time.Second
	if connMaxLifetime > 0 && connMaxLifetime < idleTimeout {
		idleTimeout = connMaxLifetime
	}
	dialer := &net.Dialer{Timeout: dialTimeout, KeepAlive: 30 * time.Second}
	return &http.Transport{
		Proxy:                 http.ProxyFromEnvironment,
		DialContext:           dialer.DialContext,
		MaxIdleConns:          256,
		MaxIdleConnsPerHost:   128,
		MaxConnsPerHost:       0,
		WriteBufferSize:       32 << 10,
		ReadBufferSize:        32 << 10,
		IdleConnTimeout:       idleTimeout,
		TLSHandshakeTimeout:   tlsTimeout,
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

func resolveHTTPClient(client *http.Client, connectTimeout, connMaxLifetime time.Duration) *http.Client {
	if client != nil {
		return client
	}
	if connectTimeout > 0 || connMaxLifetime > 0 {
		return &http.Client{Transport: newHTTPTransportWithOptions(connectTimeout, connMaxLifetime)}
	}
	return sharedHTTPClient()
}

type credential struct {
	raw    string
	header []string
	err    *SdkError
}

func validHeaderCredential(raw string) bool {
	for i := 0; i < len(raw); i++ {
		c := raw[i]
		if c == '\r' || c == '\n' || c == 0 {
			return false
		}
	}
	for _, r := range raw {
		if r > 0xff {
			return false
		}
	}
	return true
}

func newCredential(raw string) *credential {
	if raw == "" {
		return nil
	}
	if !validHeaderCredential(raw) {
		return &credential{
			raw: raw,
			err: invalidRequestError("Credential contains invalid header characters.", nil),
		}
	}
	return &credential{raw: raw, header: []string{"Bearer " + raw}}
}

type transportSettings struct {
	root                string
	filesRoot           string
	regionURLs          map[string]string
	client              *http.Client
	headers             http.Header
	timeout             time.Duration
	connectTimeout      time.Duration
	progressTimeout     time.Duration
	bookmarkTTL         time.Duration
	connMaxLifetime     time.Duration
	attempts            int
	forwardBookmarks    bool
	autoBatch           bool
	recoverTransactions bool
	now                 func() time.Time
}

type transportConfig struct {
	root                string
	parsedRoot          *url.URL
	filesRoot           string
	regionURLs          map[string]string
	client              *http.Client
	guarded             *http.Client
	headers             http.Header
	headerErr           error
	hasAccept           bool
	hasAuth             bool
	hasBookmark         bool
	hasAffinity         bool
	forwardBookmarks    bool
	autoBatch           bool
	recoverTransactions bool
	timeout             time.Duration
	connectTimeout      time.Duration
	progressTimeout     time.Duration
	bookmarkTTL         time.Duration
	connMaxLifetime     time.Duration
	attempts            int
	now                 func() time.Time
}

func newTransportConfig(s transportSettings) *transportConfig {
	root := trimTrailingSlashes(s.root)
	var parsedRoot *url.URL
	if u, err := url.Parse(root); err == nil && (u.Scheme == "http" || u.Scheme == "https") && u.Host != "" && u.User == nil && u.RawPath == "" && u.RawQuery == "" && u.Fragment == "" {
		parsedRoot = u
	}
	cfg := &transportConfig{
		root:                root,
		parsedRoot:          parsedRoot,
		filesRoot:           trimTrailingSlashes(s.filesRoot),
		regionURLs:          s.regionURLs,
		client:              s.client,
		forwardBookmarks:    s.forwardBookmarks,
		autoBatch:           s.autoBatch,
		recoverTransactions: s.recoverTransactions,
		timeout:             s.timeout,
		connectTimeout:      s.connectTimeout,
		progressTimeout:     s.progressTimeout,
		bookmarkTTL:         s.bookmarkTTL,
		connMaxLifetime:     s.connMaxLifetime,
		attempts:            s.attempts,
		now:                 s.now,
	}
	cfg.guarded = guardRedirects(resolveHTTPClient(s.client, s.connectTimeout, s.connMaxLifetime))
	cfg.headers = make(http.Header, len(s.headers))
	for name, values := range s.headers {
		if err := checkHeader(name, values); err != nil {
			cfg.headerErr = err
			continue
		}
		canon := http.CanonicalHeaderKey(name)
		cfg.headers[canon] = append([]string(nil), values...)
	}
	_, cfg.hasAccept = cfg.headers["Accept"]
	_, cfg.hasAuth = cfg.headers["Authorization"]
	_, cfg.hasBookmark = cfg.headers[canonBookmark]
	_, cfg.hasAffinity = cfg.headers[canonAffinity]
	return cfg
}

func (c *transportConfig) settings() transportSettings {
	return transportSettings{
		root:                c.root,
		filesRoot:           c.filesRoot,
		regionURLs:          c.regionURLs,
		client:              c.client,
		headers:             c.headers,
		timeout:             c.timeout,
		connectTimeout:      c.connectTimeout,
		progressTimeout:     c.progressTimeout,
		bookmarkTTL:         c.bookmarkTTL,
		connMaxLifetime:     c.connMaxLifetime,
		attempts:            c.attempts,
		forwardBookmarks:    c.forwardBookmarks,
		autoBatch:           c.autoBatch,
		recoverTransactions: c.recoverTransactions,
		now:                 c.now,
	}
}

func ensureNowWith(now *time.Time, clock func() time.Time) time.Time {
	if now.IsZero() {
		if clock != nil {
			*now = clock()
		} else {
			*now = time.Now()
		}
	}
	return *now
}

func requestHost(u *url.URL) string {
	if u == nil {
		return ""
	}
	return strings.ToLower(u.Hostname())
}

func allowed(list []int, status int) bool {
	for _, s := range list {
		if s == status {
			return true
		}
	}
	return false
}

func readAllPartial(r io.Reader, limit int64) ([]byte, error) {
	if limit > 0 {
		r = io.LimitReader(r, limit)
	}
	var buf bytes.Buffer
	_, err := buf.ReadFrom(r)
	return buf.Bytes(), err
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

type timeoutHandle struct {
	timer *time.Timer
	ctl   atomic.Pointer[reqCtl]
}

var timeoutHandlePool sync.Pool

func acquireTimeoutHandle(d time.Duration, ctl *reqCtl) *timeoutHandle {
	if v := timeoutHandlePool.Get(); v != nil {
		h := v.(*timeoutHandle)
		h.ctl.Store(ctl)
		h.timer.Reset(d)
		return h
	}
	h := &timeoutHandle{}
	h.ctl.Store(ctl)
	h.timer = time.AfterFunc(d, func() {
		if c := h.ctl.Load(); c != nil {
			c.cancel(errRequestTimeout)
		}
	})
	return h
}

type nopCloseBytesReader struct {
	bytes.Reader
}

func (nopCloseBytesReader) Close() error { return nil }

type reqCtl struct {
	parent               context.Context
	ctx                  context.Context
	cancel               context.CancelCauseFunc
	th                   *timeoutHandle
	bodyReader           nopCloseBytesReader
	timeout              time.Duration
	deadline             time.Time
	watch                *progressWatch
	attempts             int
	override             bool
	useReadToken         bool
	checkedReadToken     bool
	initialReadToken     *cachedReadToken
	credential           string
	readProject          string
	rewrittenReadProject string
	inferredProject      bool
	dbKey                string
	pinnedOrigin         string
}

func (r *reqCtl) stopTimer() {
	if h := r.th; h != nil {
		r.th = nil
		if h.timer.Stop() {
			h.ctl.Store(nil)
			timeoutHandlePool.Put(h)
		}
	}
}

func (r *reqCtl) release() {
	r.stopTimer()
	if r.watch != nil {
		r.watch.stop()
	}
	if r.cancel != nil {
		r.cancel(nil)
	}
}

func (r *reqCtl) classify(err error) *SdkError {
	var sdkErr *SdkError
	if errors.As(err, &sdkErr) {
		return sdkErr
	}
	if r.cancel != nil {
		switch context.Cause(r.ctx) {
		case errRequestTimeout:
			return timeoutError("Request timed out after "+r.timeout.String()+".", errRequestTimeout)
		case errNoProgress:
			return timeoutError("Request made no progress for "+r.watch.limit.String()+".", errNoProgress)
		}
	}
	if r.parent.Err() != nil {
		return contextError(r.parent, err)
	}
	return networkError(err)
}

func (t *transport) resolveTimeout(opts *RequestOptions, long bool) time.Duration {
	if opts != nil && opts.Timeout != 0 {
		return opts.Timeout
	}
	if long {
		return 0
	}
	if t.cfg.timeout != 0 {
		return t.cfg.timeout
	}
	return DefaultTimeout
}

func (t *transport) resolveProgressTimeout(opts *RequestOptions) time.Duration {
	if opts != nil && opts.ProgressTimeout > 0 {
		return opts.ProgressTimeout
	}
	if t.cfg.progressTimeout > 0 {
		return t.cfg.progressTimeout
	}
	return DefaultProgressTimeout
}

func (t *transport) resolveAttempts(opts *RequestOptions, callMax int) int {
	if opts != nil && opts.MaxAttempts > 0 {
		return opts.MaxAttempts
	}
	if callMax > 0 {
		return callMax
	}
	if t.cfg.attempts > 0 {
		return t.cfg.attempts
	}
	return DefaultMaxAttempts
}

func applyCallHeaders(dst, src http.Header, override *bool) error {
	if len(src) == 0 {
		return nil
	}
	for name, values := range src {
		if err := checkHeader(name, values); err != nil {
			return err
		}
		canon := http.CanonicalHeaderKey(name)
		dst[canon] = values
		*override = *override || canon == "Authorization"
	}
	return nil
}

func isUnreservedSegment(s string) bool {
	for i := 0; i < len(s); i++ {
		c := s[i]
		if ('a' <= c && c <= 'z') || ('A' <= c && c <= 'Z') || ('0' <= c && c <= '9') || c == '-' || c == '_' || c == '.' || c == '~' {
			continue
		}
		return false
	}
	return true
}

func hasPathSpecial(s string) bool {
	for i := 0; i < len(s); i++ {
		c := s[i]
		if c == '%' || c == '?' || c == '#' {
			return true
		}
	}
	return false
}

func newFastRequest(ctx context.Context, method string, parsedRoot *url.URL, reqPath string, br *nopCloseBytesReader, body io.Reader, headerCap int) *http.Request {
	u := *parsedRoot
	if parsedRoot.Path != "" {
		u.Path = parsedRoot.Path + reqPath
	} else {
		u.Path = reqPath
	}
	req := http.Request{
		Method:     method,
		URL:        &u,
		Proto:      "HTTP/1.1",
		ProtoMajor: 1,
		ProtoMinor: 1,
		Header:     make(http.Header, headerCap),
		Host:       u.Host,
	}
	if br != nil {
		n := br.Len()
		req.ContentLength = int64(n)
		if n == 0 {
			req.Body = http.NoBody
			req.GetBody = func() (io.ReadCloser, error) { return http.NoBody, nil }
		} else {
			req.Body = br
			snapshot := *br
			req.GetBody = func() (io.ReadCloser, error) {
				r := snapshot
				return &r, nil
			}
		}
	} else if body != nil {
		if rc, ok := body.(io.ReadCloser); ok {
			req.Body = rc
		} else {
			req.Body = io.NopCloser(body)
		}
	}
	return req.WithContext(ctx)
}

func fastDatabaseRouteKey(path string) string {
	if idx := strings.IndexByte(path, '?'); idx >= 0 {
		path = path[:idx]
	}
	if len(path) > 0 && path[0] == '/' {
		path = path[1:]
	}
	if path == "" {
		return ""
	}
	s1 := strings.IndexByte(path, '/')
	if s1 < 0 {
		return ""
	}
	p0 := path[:s1]
	rest := path[s1+1:]
	if p0 == "databases" {
		s2 := strings.IndexByte(rest, '/')
		if s2 < 0 {
			s2 = len(rest)
		}
		if s2 == 0 {
			return ""
		}
		return "/" + unescapeSegment(rest[:s2])
	}
	if p0 == "projects" {
		s2 := strings.IndexByte(rest, '/')
		if s2 <= 0 {
			return ""
		}
		p1 := rest[:s2]
		rest = rest[s2+1:]
		s3 := strings.IndexByte(rest, '/')
		if s3 < 0 || rest[:s3] != "databases" {
			return ""
		}
		rest = rest[s3+1:]
		s4 := strings.IndexByte(rest, '/')
		if s4 < 0 {
			s4 = len(rest)
		}
		if s4 == 0 {
			return ""
		}
		return unescapeSegment(p1) + "/" + unescapeSegment(rest[:s4])
	}
	return ""
}
