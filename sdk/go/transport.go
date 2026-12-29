package terrascale

import (
	"bytes"
	"context"
	"errors"
	"io"
	"net"
	"net/http"
	"net/url"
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
	Headers     http.Header
	Timeout     time.Duration
	MaxAttempts int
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
		MaxIdleConns:          512,
		MaxIdleConnsPerHost:   256,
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
	filesRoot        string
	regionURLs       map[string]string
	client           *http.Client
	guarded          *http.Client
	headers          http.Header
	headerErr        error
	hasAccept        bool
	hasBookmark      bool
	hasAffinity      bool
	forwardBookmarks bool
	autoBatch        bool
	timeout          time.Duration
	attempts         int
}

type transport struct {
	cfg          *transportConfig
	token        atomic.Pointer[credential]
	apiKey       *credential
	source       *tokenSource
	exclusive    bool
	bookmark     *CausalBookmark
	affinity     regionAffinity
	readTokens   *readTokenCache
	regionHints  *regionHintCache
	queueBatcher *queueBatchHub
}

func newTransportConfig(root, filesRoot string, regionURLs map[string]string, client *http.Client, headers http.Header, timeout time.Duration, attempts int, forward, autoBatch bool) *transportConfig {
	cfg := &transportConfig{
		root:             trimTrailingSlashes(root),
		filesRoot:        trimTrailingSlashes(filesRoot),
		regionURLs:       regionURLs,
		client:           client,
		forwardBookmarks: forward,
		autoBatch:        autoBatch,
		timeout:          timeout,
		attempts:         attempts,
	}
	cfg.guarded = guardRedirects(client)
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
	_, cfg.hasAffinity = cfg.headers[canonAffinity]
	return cfg
}

func newTransport(cfg *transportConfig, token string, apiKey *credential, source *tokenSource, bookmark string) *transport {
	t := &transport{
		cfg:         cfg,
		apiKey:      apiKey,
		source:      source,
		bookmark:    NewCausalBookmark(bookmark),
		readTokens:  newReadTokenCache(),
		regionHints: newRegionHintCache(cfg.root, cfg.regionURLs),
	}
	t.queueBatcher = newQueueBatchHub(t)
	t.token.Store(newCredential(token))
	return t
}

func (t *transport) derive(out *transport) *transport {
	out.affinity.inherit(&t.affinity)
	out.regionHints = t.regionHints
	return out
}

func (t *transport) tokenValue() string {
	if c := t.token.Load(); c != nil {
		return c.raw
	}
	return ""
}

func (t *transport) setToken(token string) {
	t.token.Store(newCredential(token))
	t.readTokens.clear()
}

func (t *transport) withToken(token string) *transport {
	out := t.derive(newTransport(t.cfg, token, nil, nil, t.bookmark.Get()))
	out.exclusive = true
	return out
}

func (t *transport) withHeaders(headers http.Header) *transport {
	merged := make(http.Header, len(t.cfg.headers)+len(headers))
	for name, values := range t.cfg.headers {
		merged[name] = values
	}
	for name, values := range headers {
		merged[http.CanonicalHeaderKey(name)] = values
	}
	cfg := newTransportConfig(t.cfg.root, t.cfg.filesRoot, t.cfg.regionURLs, t.cfg.client, merged, t.cfg.timeout, t.cfg.attempts, t.cfg.forwardBookmarks, t.cfg.autoBatch)
	if cfg.headerErr == nil {
		cfg.headerErr = t.cfg.headerErr
	}
	out := t.derive(newTransport(cfg, t.tokenValue(), t.apiKey, t.source, t.bookmark.Get()))
	out.exclusive = t.exclusive
	return out
}

type call struct {
	method        string
	path          string
	query         *queryParams
	json          any
	rawJSON       []byte
	body          io.Reader
	contentLength int64
	contentType   string
	accept        string
	headers       http.Header
	allow         []int
	idem          bool
	long          bool
	grace         time.Duration
	contain       bool
	files         bool
	readToken     bool
	readProject   string
}

func (c *call) idempotent() bool {
	return c.idem || c.method == http.MethodGet || c.method == http.MethodHead
}

type reqCtl struct {
	parent               context.Context
	ctx                  context.Context
	cancel               context.CancelCauseFunc
	timer                *time.Timer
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
	if r.timer != nil {
		r.timer.Stop()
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

func (t *transport) resolveAttempts(opts *RequestOptions) int {
	if opts != nil && opts.MaxAttempts > 0 {
		return opts.MaxAttempts
	}
	if t.cfg.attempts > 0 {
		return t.cfg.attempts
	}
	return DefaultMaxAttempts
}

func ensureNow(now *time.Time) time.Time {
	if now.IsZero() {
		*now = time.Now()
	}
	return *now
}

func applyCallHeaders(dst, src http.Header, override *bool) error {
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
	body, isJSON, err := c.encodeBody()
	if err != nil {
		return nil, nil, err
	}
	var now time.Time
	ctl := &reqCtl{parent: ctx, ctx: ctx, attempts: t.resolveAttempts(opts)}
	timeout := t.resolveTimeout(opts, c.long)
	if timeout > 0 && c.grace > 0 {
		timeout += c.grace
	}
	if timeout > 0 || c.long {
		reqCtx, cancel := context.WithCancelCause(ctx)
		ctl.ctx = reqCtx
		ctl.cancel = cancel
	}
	if timeout > 0 {
		now = time.Now()
		ctl.timeout = timeout
		ctl.deadline = now.Add(timeout)
		ctl.timer = time.AfterFunc(timeout, func() { ctl.cancel(errRequestTimeout) })
	}
	if c.long {
		ctl.watch = newProgressWatch(DefaultProgressTimeout, ctl.cancel)
	}
	root := t.cfg.root
	dbKey := ""
	pinnedOrigin := ""
	if c.files {
		root = t.cfg.filesRoot
	} else {
		dbKey = databaseRouteKey(c.path)
		if dbKey != "" && !t.regionHints.empty() {
			if pinned := t.regionHints.get(dbKey, ensureNow(&now)); pinned != "" {
				root, pinnedOrigin = pinned, pinned
			}
		}
	}
	bm := ""
	if t.cfg.forwardBookmarks && !t.cfg.hasBookmark {
		bm = t.bookmark.activeFor(dbKey, ensureNow(&now))
	}
	inferredProject := isInferredProjectPath(c.path)
	reqPath := c.path
	if c.readToken && t.source == nil && !t.cfg.hasBookmark && bm == "" && (opts == nil || len(opts.Headers) == 0) && len(c.headers) == 0 {
		ctl.checkedReadToken = true
		if !t.readTokens.empty() {
			if tok := t.readTokens.get(c.readProject, t.staticToken(), ensureNow(&now)); tok != nil {
				ctl.initialReadToken = tok
				if !c.files && dbKey != "" && c.readProject == "" && inferredProject {
					ctl.rewrittenReadProject = tok.projectID
					reqPath = "/projects/" + url.PathEscape(tok.projectID) + reqPath
				}
			}
		}
	}
	req, err := http.NewRequestWithContext(ctl.ctx, c.method, buildURL(root, reqPath, c.query), body)
	if err != nil {
		ctl.release()
		return nil, nil, invalidRequestError("Failed to prepare request: "+err.Error(), err)
	}
	if c.body != nil {
		if c.contentLength > 0 {
			req.ContentLength = c.contentLength
		}
		containRequestBody(req)
	}
	if ctl.watch != nil {
		ctl.watch.wrapRequest(req)
	}
	h := req.Header
	if h == nil || len(t.cfg.headers) > 2 {
		h = make(http.Header, len(t.cfg.headers)+6)
		req.Header = h
	}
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
	if bm != "" {
		h[canonBookmark] = []string{bm}
	}
	if !t.cfg.hasAffinity && !t.affinity.empty() {
		if value := t.affinity.header(ensureNow(&now)); value != nil {
			h[canonAffinity] = value
		}
	}
	if opts != nil {
		if err := applyCallHeaders(h, opts.Headers, &ctl.override); err != nil {
			ctl.release()
			return nil, nil, err
		}
	}
	if err := applyCallHeaders(h, c.headers, &ctl.override); err != nil {
		ctl.release()
		return nil, nil, err
	}
	if c.accept != "" {
		h["Accept"] = []string{c.accept}
	}
	if isJSON {
		h["Content-Type"] = contentJSONValue
	} else if c.body != nil {
		ct := c.contentType
		if ct == "" {
			ct = "application/octet-stream"
		}
		h["Content-Type"] = []string{ct}
	}
	ctl.useReadToken = c.readToken && !ctl.override && len(h[canonBookmark]) == 0
	ctl.readProject = c.readProject
	ctl.inferredProject = inferredProject
	ctl.dbKey = dbKey
	ctl.pinnedOrigin = pinnedOrigin
	return req, ctl, nil
}

func (t *transport) send(ctx context.Context, c *call, accept string) (*http.Response, *reqCtl, error) {
	req, ctl, err := t.prepare(ctx, c, accept)
	if err != nil {
		return nil, nil, err
	}
	idem := c.idempotent()
	replay := replayable(req)
	refreshed := false
	readTokenExhausted := false
	pinFallback := false
	rewrittenReadProject := ctl.rewrittenReadProject
	var renewed *bearer
	for attempt, sends := 1, 1; ; attempt, sends = attempt+1, sends+1 {
		var attemptNow time.Time
		cur, authErr := t.attemptBearer(ctl, renewed)
		if authErr != nil {
			ctl.release()
			return nil, nil, authErr
		}
		ctl.credential = cur.raw
		var usedReadToken *cachedReadToken
		if ctl.useReadToken && !readTokenExhausted {
			if sends == 1 && ctl.checkedReadToken {
				usedReadToken = ctl.initialReadToken
			} else if !t.readTokens.empty() {
				attemptNow = time.Now()
				usedReadToken = t.readTokens.get(ctl.readProject, cur.raw, attemptNow)
			}
		}
		if !c.files && ctl.dbKey != "" {
			desiredRoot := t.cfg.root
			desiredPin := ""
			if sends == 1 {
				desiredPin = ctl.pinnedOrigin
				if desiredPin != "" {
					desiredRoot = desiredPin
				}
			} else if !pinFallback && !t.regionHints.empty() {
				if pinned := t.regionHints.get(ctl.dbKey, ensureNow(&attemptNow)); pinned != "" {
					desiredRoot, desiredPin = pinned, pinned
				}
			}
			targetReadProject := ""
			if usedReadToken != nil && ctl.readProject == "" && ctl.inferredProject {
				targetReadProject = usedReadToken.projectID
			}
			if desiredPin != ctl.pinnedOrigin || targetReadProject != rewrittenReadProject {
				path := c.path
				if targetReadProject != "" {
					path = "/projects/" + url.PathEscape(targetReadProject) + path
				}
				parsed, parseErr := url.Parse(buildURL(desiredRoot, path, c.query))
				if parseErr != nil {
					ctl.release()
					return nil, nil, invalidRequestError("Failed to prepare request: "+parseErr.Error(), parseErr)
				}
				req.URL = parsed
				req.Host = ""
				ctl.pinnedOrigin = desiredPin
				rewrittenReadProject = targetReadProject
			}
		}
		if usedReadToken != nil {
			req.Header["Authorization"] = usedReadToken.header
		} else if !ctl.override {
			cur.apply(req.Header, t.cfg.headers["Authorization"])
		}
		guarded := usedReadToken != nil || (cur.provided && !ctl.override)
		resp, failure := t.attempt(ctl, req, c, sends, idem, guarded)
		if failure == nil {
			return resp, ctl, nil
		}
		fallback := ctl.pinnedOrigin != "" && ctl.dbKey != "" && isPinFallbackFailure(failure)
		firstPinFallback := fallback && !pinFallback
		if fallback {
			t.regionHints.evict(ctl.dbKey, ctl.pinnedOrigin)
			pinFallback = true
		}
		if usedReadToken != nil && replay && failure.Kind == KindHTTP && failure.Status == http.StatusUnauthorized {
			t.readTokens.evict(usedReadToken.projectID, usedReadToken.raw)
			readTokenExhausted = true
			attempt--
			continue
		}
		if cur.provided && !ctl.override && replay && !refreshed && failure.Kind == KindHTTP && failure.Status == http.StatusUnauthorized {
			refreshed = true
			if next, ok := t.renew(ctl.ctx, cur.raw); ok {
				renewed = &next
				attempt--
				continue
			}
		}
		if firstPinFallback && idem && replay {
			attempt--
		}
		wait, again := ctl.retryWait(failure, attempt, replay, fallback && idem)
		if !again {
			ctl.release()
			return nil, nil, failure
		}
		if wait > 0 {
			if err := ctl.sleep(wait); err != nil {
				sdkErr := ctl.classify(err)
				ctl.release()
				return nil, nil, sdkErr
			}
		}
	}
}

func (t *transport) attemptBearer(ctl *reqCtl, renewed *bearer) (bearer, *SdkError) {
	switch {
	case ctl.override:
		return bearer{}, nil
	case renewed != nil:
		return *renewed, nil
	}
	return t.bearer(ctl.ctx)
}

func (t *transport) attempt(ctl *reqCtl, req *http.Request, c *call, sends int, idem, guarded bool) (*http.Response, *SdkError) {
	sent, probe, err := attemptRequest(req, sends, idem)
	if err != nil {
		return nil, invalidRequestError("Failed to replay request body: "+err.Error(), err)
	}
	resp, err := t.roundTrip(sent, c.contain)
	if err != nil {
		failure := ctl.classify(err)
		failure.unreached = probe.unreached()
		return nil, failure.markOutcome(idem)
	}
	if isRedirect(resp.StatusCode) && isWrite(c.method, c.path) {
		resp.Body.Close()
		return nil, redirectError(resp, c.path)
	}
	var respNow time.Time
	if values := resp.Header[canonBookmark]; len(values) > 0 {
		t.bookmark.observeScope(ctl.dbKey, values[0], ensureNow(&respNow))
	}
	if values := resp.Header[canonAffinity]; len(values) > 0 {
		t.affinity.observe(values[0])
	}
	if ctl.dbKey != "" {
		if values := resp.Header[canonRegions]; len(values) > 0 {
			t.regionHints.observe(ctl.dbKey, values[0], ensureNow(&respNow))
		}
	}
	if !ctl.override && resp.StatusCode >= 200 && resp.StatusCode < 400 {
		if values := resp.Header[canonReadToken]; len(values) > 0 {
			t.readTokens.observe(values[0], ctl.credential, ctl.inferredProject, ensureNow(&respNow))
		}
	}
	if ctl.watch != nil {
		resp.Body = ctl.watch.wrap(resp.Body)
	}
	if allowed(c.allow, resp.StatusCode) || !(retryableStatus(resp.StatusCode) || (ctl.pinnedOrigin != "" && resp.StatusCode >= 500) || guarded && resp.StatusCode == http.StatusUnauthorized) {
		return resp, nil
	}
	return nil, t.errorResponse(resp, ctl, idem)
}

func (t *transport) errorResponse(resp *http.Response, ctl *reqCtl, idem bool) *SdkError {
	buf, err := t.readBody(resp, ctl, maxErrorBody)
	if err != nil {
		return rtSdkError(err).markOutcome(idem)
	}
	defer putBuffer(buf)
	return httpError(resp, buf.Bytes()).markOutcome(idem)
}

func (t *transport) readBody(resp *http.Response, ctl *reqCtl, limit int64) (*bytes.Buffer, error) {
	var r io.Reader = resp.Body
	hint := resp.ContentLength
	if limit > 0 {
		r = io.LimitReader(resp.Body, limit)
		hint = min(hint, limit)
	}
	buf, err := readAllPooled(r, hint)
	resp.Body.Close()
	if err != nil {
		putBuffer(buf)
		failure := ctl.classify(err)
		if ctl.pinnedOrigin != "" && ctl.dbKey != "" && isPinFallbackFailure(failure) {
			t.regionHints.evict(ctl.dbKey, ctl.pinnedOrigin)
		}
		return nil, failure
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
	if resp.StatusCode < 200 || resp.StatusCode > 299 {
		failure := t.errorResponse(resp, ctl, c.idempotent())
		ctl.release()
		return nil, resp.StatusCode, failure
	}
	buf, err := t.readBody(resp, ctl, 0)
	ctl.release()
	if err != nil {
		return nil, 0, rtSdkError(err).markOutcome(c.idempotent())
	}
	defer putBuffer(buf)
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
	failure := t.errorResponse(resp, ctl, c.idempotent())
	ctl.release()
	return nil, failure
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
