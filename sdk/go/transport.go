package terrascale

import (
	"bytes"
	"context"
	"errors"
	"io"
	"net/http"
	"net/url"
	"strings"
	"sync"
	"sync/atomic"
	"time"
)

type transport struct {
	cfg                *transportConfig
	token              atomic.Pointer[credential]
	authEpoch          atomic.Uint64
	apiKey             *credential
	source             *tokenSource
	exclusive          bool
	bookmark           *CausalBookmark
	lastBookmarkStatus atomic.Pointer[string]
	affinity           regionAffinity
	readTokens         *readTokenCache
	regionHints        *regionHintCache
	diagnostics        *readDiagnostics
	inFlight           *inFlightReads
	readBatcher        *readBatcher
	readCache          *readCache
	queueBatcher       *queueBatchHub
}

func newTransport(cfg *transportConfig, token string, apiKey *credential, source *tokenSource, bookmark string) *transport {
	t := &transport{
		cfg:         cfg,
		apiKey:      apiKey,
		source:      source,
		bookmark:    newCausalBookmarkWith(bookmark, cfg.bookmarkTTL, cfg.now),
		readTokens:  newReadTokenCache(),
		regionHints: newRegionHintCache(cfg.root, cfg.regionURLs),
	}
	t.queueBatcher = newQueueBatchHub(t)
	t.token.Store(newCredential(token))
	return t
}

func (t *transport) now() time.Time {
	if t.cfg.now != nil {
		return t.cfg.now()
	}
	return time.Now()
}

func (t *transport) derive(out *transport) *transport {
	out.affinity.inherit(&t.affinity)
	out.regionHints = t.regionHints
	out.diagnostics = t.diagnostics
	out.readCache = t.readCache
	if t.diagnostics != nil {
		out.inFlight = newInFlightReads(t.diagnostics)
	}
	if t.readBatcher != nil {
		out.readBatcher = cloneReadBatcher(t.readBatcher, t.diagnostics)
	}
	return out
}

func (t *transport) isAPIKey() bool {
	return !t.exclusive && t.token.Load() == nil && t.source == nil && t.apiKey != nil
}

func (t *transport) tokenValue() string {
	if c := t.token.Load(); c != nil {
		return c.raw
	}
	return ""
}

func (t *transport) setToken(token string) {
	var oldScopeHash string
	if t.readCache != nil {
		oldScopeHash, _, _ = t.resolveCacheScope(context.Background(), nil, nil)
	}
	t.authEpoch.Add(1)
	t.token.Store(newCredential(token))
	t.readTokens.clear()
	t.inFlight.invalidate()
	if t.readCache != nil {
		t.readCache.bumpAuthEpoch()
		if oldScopeHash != "" {
			t.readCache.purgeScope(context.Background(), oldScopeHash, "token_change")
		}
	}
}

func (t *transport) lastBookmarkStatusValue() string {
	if p := t.lastBookmarkStatus.Load(); p != nil {
		return *p
	}
	return ""
}

func (t *transport) setLastBookmarkStatus(status string) {
	s := strings.TrimSpace(status)
	t.lastBookmarkStatus.Store(&s)
}

func (t *transport) withToken(token string) *transport {
	out := t.derive(newTransport(t.cfg, token, nil, nil, ""))
	out.bookmark = t.bookmark.clone()
	out.exclusive = true
	return out
}

func (t *transport) withHeaders(headers http.Header) *transport {
	s := t.cfg.settings()
	merged := make(http.Header, len(t.cfg.headers)+len(headers))
	for name, values := range t.cfg.headers {
		merged[name] = values
	}
	for name, values := range headers {
		merged[http.CanonicalHeaderKey(name)] = values
	}
	s.headers = merged
	cfg := newTransportConfig(s)
	if cfg.headerErr == nil {
		cfg.headerErr = t.cfg.headerErr
	}
	out := t.derive(newTransport(cfg, t.tokenValue(), t.apiKey, t.source, ""))
	out.bookmark = t.bookmark.clone()
	out.exclusive = t.exclusive
	return out
}

func (t *transport) withRequestOptions(opts RequestOptions) *transport {
	s := t.cfg.settings()
	if len(opts.Headers) > 0 {
		merged := make(http.Header, len(t.cfg.headers)+len(opts.Headers))
		for name, values := range t.cfg.headers {
			merged[name] = values
		}
		for name, values := range opts.Headers {
			merged[http.CanonicalHeaderKey(name)] = values
		}
		s.headers = merged
	}
	if opts.Timeout != 0 {
		s.timeout = opts.Timeout
	}
	if opts.ProgressTimeout > 0 {
		s.progressTimeout = opts.ProgressTimeout
	}
	if opts.MaxAttempts > 0 {
		s.attempts = opts.MaxAttempts
	}
	cfg := newTransportConfig(s)
	if cfg.headerErr == nil {
		cfg.headerErr = t.cfg.headerErr
	}
	out := t.derive(newTransport(cfg, t.tokenValue(), t.apiKey, t.source, ""))
	out.bookmark = t.bookmark.clone()
	out.exclusive = t.exclusive
	return out
}

type call struct {
	method          string
	path            string
	query           *queryParams
	json            any
	rawJSON         []byte
	body            io.Reader
	contentLength   int64
	contentType     string
	accept          string
	headers         http.Header
	allow           []int
	idem            bool
	long            bool
	grace           time.Duration
	contain         bool
	files           bool
	readToken       bool
	readProject     string
	maxAttempts     int
	atomicWrite     bool
	dbKey           string
	dbKeySet        bool
	notGlobal       bool
	inferredProject bool
}

func (c *call) idempotent() bool {
	return c.idem || c.method == http.MethodGet || c.method == http.MethodHead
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
	ctl := &reqCtl{
		parent:   ctx,
		ctx:      ctx,
		attempts: t.resolveAttempts(opts, c.maxAttempts),
		override: t.cfg.hasAuth && !t.exclusive,
	}
	var body io.Reader
	var bodyReader *nopCloseBytesReader
	isJSON := false
	if c.rawJSON != nil {
		isJSON = true
		ctl.bodyReader.Reset(c.rawJSON)
		bodyReader = &ctl.bodyReader
		body = bodyReader
	} else if c.json != nil {
		encoded, err := marshalJSON(c.json)
		if err != nil {
			return nil, nil, invalidRequestError("Failed to encode request body: "+err.Error(), err)
		}
		isJSON = true
		ctl.bodyReader.Reset(encoded)
		bodyReader = &ctl.bodyReader
		body = bodyReader
	} else if c.body != nil {
		body = c.body
	}
	var now time.Time
	timeout := t.resolveTimeout(opts, c.long)
	if timeout > 0 && c.grace > 0 {
		timeout += c.grace
	}
	needWatch := c.long || (opts != nil && opts.ProgressTimeout > 0)
	if timeout > 0 {
		wallNow := time.Now()
		deadline := wallNow.Add(timeout)
		if t.cfg.now == nil {
			now = wallNow
		}
		useTimer := true
		if !needWatch {
			if dl, ok := ctx.Deadline(); ok && !deadline.Before(dl) {
				useTimer = false
			}
		}
		if useTimer || needWatch {
			reqCtx, cancel := context.WithCancelCause(ctx)
			ctl.ctx = reqCtx
			ctl.cancel = cancel
		}
		if useTimer {
			ctl.timeout = timeout
			ctl.deadline = deadline
			ctl.th = acquireTimeoutHandle(timeout, ctl)
		}
	} else if needWatch {
		reqCtx, cancel := context.WithCancelCause(ctx)
		ctl.ctx = reqCtx
		ctl.cancel = cancel
	}
	if needWatch {
		ctl.watch = newProgressWatch(t.resolveProgressTimeout(opts), ctl.cancel)
	}
	root := t.cfg.root
	dbKey := ""
	pinnedOrigin := ""
	if c.files {
		root = t.cfg.filesRoot
	} else {
		if c.dbKeySet {
			dbKey = c.dbKey
		} else {
			dbKey = fastDatabaseRouteKey(c.path)
		}
		if dbKey != "" && !t.regionHints.empty() {
			if pinned := t.regionHints.get(dbKey, ensureNowWith(&now, t.cfg.now)); pinned != "" {
				root, pinnedOrigin = pinned, pinned
			}
		}
	}
	bm := ""
	if t.cfg.forwardBookmarks && !t.cfg.hasBookmark && !t.bookmark.empty() && (c.notGlobal || !isGlobalRoute(c.path)) {
		bm = t.bookmark.activeFor(dbKey, ensureNowWith(&now, t.cfg.now))
	}
	inferredProject := c.inferredProject
	if !c.dbKeySet {
		inferredProject = isInferredProjectPath(c.path)
	}
	reqPath := c.path
	useReadToken := c.readToken && !strings.Contains(dbKey, "/tsdb_")
	if useReadToken && t.source == nil && !ctl.override && !t.cfg.hasBookmark && bm == "" && (opts == nil || len(opts.Headers) == 0) && len(c.headers) == 0 {
		ctl.checkedReadToken = true
		if !t.readTokens.empty() {
			if tok := t.readTokens.get(c.readProject, t.staticToken(), ensureNowWith(&now, t.cfg.now)); tok != nil {
				ctl.initialReadToken = tok
				if !c.files && dbKey != "" && c.readProject == "" && inferredProject {
					ctl.rewrittenReadProject = tok.projectID
					reqPath = "/projects/" + url.PathEscape(tok.projectID) + reqPath
				}
			}
		}
	}
	var req *http.Request
	if !c.files && pinnedOrigin == "" && c.query.empty() && t.cfg.parsedRoot != nil && !hasPathSpecial(reqPath) {
		req = newFastRequest(ctl.ctx, c.method, t.cfg.parsedRoot, reqPath, bodyReader, body, len(t.cfg.headers)+4)
	} else {
		var err error
		req, err = http.NewRequestWithContext(ctl.ctx, c.method, buildURL(root, reqPath, c.query), body)
		if err != nil {
			ctl.release()
			return nil, nil, invalidRequestError("Failed to prepare request: "+err.Error(), err)
		}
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
	if len(t.cfg.headers) > 0 {
		for name, values := range t.cfg.headers {
			h[name] = values
		}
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
		if value := t.affinity.header(ensureNowWith(&now, t.cfg.now)); value != nil {
			h[canonAffinity] = value
		}
	}
	if opts != nil {
		if err := applyCallHeaders(h, opts.Headers, &ctl.override); err != nil {
			ctl.release()
			return nil, nil, err
		}
	}
	if len(c.headers) > 0 {
		if err := applyCallHeaders(h, c.headers, &ctl.override); err != nil {
			ctl.release()
			return nil, nil, err
		}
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
	ctl.useReadToken = useReadToken && !ctl.override && len(h[canonBookmark]) == 0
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
	writeCall := isWrite(c.method, c.path)
	replay := replayable(req)
	refreshed := false
	readTokenExhausted := false
	pinFallback := false
	pinFallbackUsed := false
	rewrittenReadProject := ctl.rewrittenReadProject
	var renewed *bearer
	for attempt, sends := 1, 1; ; attempt, sends = attempt+1, sends+1 {
		if ctl.watch != nil {
			ctl.watch.reset()
		}
		var attemptNow time.Time
		startEpoch := t.authEpoch.Load()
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
				attemptNow = t.now()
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
				if pinned := t.regionHints.get(ctl.dbKey, ensureNowWith(&attemptNow, t.cfg.now)); pinned != "" {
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
		resp, failure := t.attempt(ctl, req, c, sends, idem, guarded, writeCall, startEpoch)
		if failure == nil {
			return resp, ctl, nil
		}
		fallback := ctl.pinnedOrigin != "" && ctl.dbKey != "" && isPinFallbackFailure(failure)
		firstPinFallback := fallback && !pinFallback
		if fallback {
			t.regionHints.markFailed(ctl.dbKey, ctl.pinnedOrigin, t.now())
			pinFallback = true
		}
		if usedReadToken != nil && replay && failure.Kind == KindHTTP && failure.Status == http.StatusUnauthorized {
			t.readTokens.evict(usedReadToken.projectID, usedReadToken.raw)
			readTokenExhausted = true
			if !ctl.canRetryNow() {
				ctl.release()
				return nil, nil, failure
			}
			attempt--
			continue
		}
		if cur.provided && !ctl.override && replay && !refreshed && failure.Kind == KindHTTP && failure.Status == http.StatusUnauthorized {
			if !ctl.canRetryNow() {
				ctl.release()
				return nil, nil, failure
			}
			refreshed = true
			if next, ok := t.renew(ctl.ctx, cur.raw); ok {
				if !ctl.canRetryNow() {
					ctl.release()
					return nil, nil, failure
				}
				renewed = &next
				attempt--
				continue
			}
		}
		if firstPinFallback && idem && replay && !pinFallbackUsed && ctl.attempts > 1 {
			pinFallbackUsed = true
			if !ctl.canRetryNow() || failure.OutcomeUnknown || neverRetryable(failure.Code) {
				ctl.release()
				return nil, nil, failure
			}
			continue
		}
		socketReset := failure.socketReset && !writeCall
		wait, again := ctl.retryWait(failure, attempt, replay, fallback && idem, socketReset)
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

func (t *transport) attempt(ctl *reqCtl, req *http.Request, c *call, sends int, idem, guarded, writeCall bool, startEpoch uint64) (*http.Response, *SdkError) {
	attemptStart := time.Now()
	sent, probe, err := attemptRequest(req, sends, idem, c.atomicWrite, writeCall)
	if err != nil {
		return nil, invalidRequestError("Failed to replay request body: "+err.Error(), err)
	}
	resp, err := t.roundTrip(sent, c.contain)
	if err != nil {
		failure := ctl.classify(err)
		failure.unreached = probe.unreached()
		failure.socketReset = isSocketReset(err, probe.connReused())
		failure.Elapsed = time.Since(attemptStart)
		failure.OriginHost = requestHost(req.URL)
		failure.ResponseHeadersReceived = false
		return nil, failure.markOutcomeFor(idem, c.atomicWrite)
	}
	putConnProbe(probe)
	if isRedirect(resp.StatusCode) && writeCall {
		resp.Body.Close()
		failure := redirectError(resp, c.path)
		failure.Elapsed = time.Since(attemptStart)
		failure.OriginHost = requestHost(req.URL)
		failure.ResponseHeadersReceived = true
		return nil, failure
	}
	if t.diagnostics != nil && (c.method == http.MethodGet || c.method == http.MethodHead) {
		t.diagnostics.recordCFResponse(c.path, resp.Header.Get(cfCacheStatusHeader))
	}
	var respNow time.Time
	if values := resp.Header[canonBookmarkStatus]; len(values) > 0 {
		t.setLastBookmarkStatus(values[0])
	} else {
		t.setLastBookmarkStatus("")
	}
	if values := resp.Header[canonBookmark]; len(values) > 0 {
		t.bookmark.observeScope(ctl.dbKey, values[0], ensureNowWith(&respNow, t.cfg.now))
	}
	if writeCall {
		if values := resp.Header[canonAffinity]; len(values) > 0 {
			t.affinity.observe(values[0])
		}
	}
	if ctl.dbKey != "" && resp.StatusCode < http.StatusInternalServerError {
		if values := resp.Header[canonRegions]; len(values) > 0 {
			t.regionHints.observe(ctl.dbKey, values[0], ensureNowWith(&respNow, t.cfg.now))
		}
	}
	if !t.exclusive && !ctl.override && ((resp.StatusCode >= 200 && resp.StatusCode < 300) || resp.StatusCode == http.StatusNotModified) {
		if values := resp.Header[canonReadToken]; len(values) > 0 && t.authEpoch.Load() == startEpoch {
			for _, raw := range values {
				t.readTokens.observe(raw, ctl.credential, ctl.inferredProject, ensureNowWith(&respNow, t.cfg.now))
			}
		}
	}
	if ctl.watch != nil {
		resp.Body = ctl.watch.wrap(resp.Body)
	}
	if allowed(c.allow, resp.StatusCode) || !(retryableStatus(resp.StatusCode) || (ctl.pinnedOrigin != "" && resp.StatusCode >= 500) || guarded && resp.StatusCode == http.StatusUnauthorized) {
		return resp, nil
	}
	failure := t.errorResponse(resp, ctl, idem, c.atomicWrite)
	failure.Elapsed = time.Since(attemptStart)
	failure.OriginHost = requestHost(req.URL)
	failure.ResponseHeadersReceived = true
	return nil, failure
}

func (t *transport) errorResponse(resp *http.Response, ctl *reqCtl, idem, atomicWrite bool) *SdkError {
	partial, err := readAllPartial(resp.Body, maxErrorBody)
	resp.Body.Close()
	if err != nil {
		failure := ctl.classify(err)
		if ctl.pinnedOrigin != "" && ctl.dbKey != "" && isPinFallbackFailure(failure) {
			t.regionHints.markFailed(ctl.dbKey, ctl.pinnedOrigin, t.now())
		}
		if ctl.parent.Err() != nil {
			out := rtSdkError(failure)
			out.ResponseHeadersReceived = true
			return out.markOutcomeFor(idem, atomicWrite)
		}
	}
	out := httpError(resp, partial)
	out.ResponseHeadersReceived = true
	return out.markOutcomeFor(idem, atomicWrite)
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
		failure.ResponseHeadersReceived = true
		if ctl.pinnedOrigin != "" && ctl.dbKey != "" && isPinFallbackFailure(failure) {
			t.regionHints.markFailed(ctl.dbKey, ctl.pinnedOrigin, t.now())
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
	if t.readCache != nil || t.inFlight != nil || t.diagnostics != nil {
		if c.method == http.MethodGet && !c.files && c.accept == "" {
			return t.doReadWithCache(ctx, c, out)
		}
		resp, ctl, err := t.sendTracked(ctx, c, mediaJSON)
		if err != nil {
			return nil, 0, err
		}
		return t.finishJSONResponse(resp, ctl, c, out)
	}
	resp, ctl, err := t.send(ctx, c, mediaJSON)
	if err != nil {
		return nil, 0, err
	}
	return t.finishJSONResponse(resp, ctl, c, out)
}

func (t *transport) finishJSONResponse(resp *http.Response, ctl *reqCtl, c *call, out any) (http.Header, int, error) {
	if resp.StatusCode < 200 || resp.StatusCode > 299 {
		failure := t.errorResponse(resp, ctl, c.idempotent(), c.atomicWrite)
		if resp.Request != nil {
			failure.OriginHost = requestHost(resp.Request.URL)
		}
		ctl.release()
		return nil, resp.StatusCode, failure
	}
	buf, err := t.readBody(resp, ctl, 0)
	ctl.release()
	if err != nil {
		failure := rtSdkError(err)
		failure.ResponseHeadersReceived = true
		if resp.Request != nil {
			failure.OriginHost = requestHost(resp.Request.URL)
		}
		return nil, 0, failure.markOutcomeFor(c.idempotent(), c.atomicWrite)
	}
	defer putBuffer(buf)
	if err := decodeBody(buf.Bytes(), resp.StatusCode, out); err != nil {
		var sdkErr *SdkError
		if errors.As(err, &sdkErr) {
			sdkErr.ResponseHeadersReceived = true
			if resp.Request != nil {
				sdkErr.OriginHost = requestHost(resp.Request.URL)
			}
			sdkErr.markOutcomeFor(c.idempotent(), c.atomicWrite)
		}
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
	resp, ctl, err := t.sendTracked(ctx, c, accept)
	if err != nil {
		return nil, err
	}
	if (resp.StatusCode >= 200 && resp.StatusCode <= 299) || allowed(c.allow, resp.StatusCode) {
		ctl.stopTimer()
		resp.Body = &streamBody{ReadCloser: resp.Body, ctl: ctl}
		return resp, nil
	}
	failure := t.errorResponse(resp, ctl, c.idempotent(), c.atomicWrite)
	if resp.Request != nil {
		failure.OriginHost = requestHost(resp.Request.URL)
	}
	ctl.release()
	return nil, failure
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
