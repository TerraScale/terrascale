package terrascale

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"net/http"
	"slices"
	"strings"
	"time"
)

func cloneReadBatcher(src *readBatcher, diag *readDiagnostics) *readBatcher {
	if src == nil {
		return nil
	}
	return &readBatcher{
		window:       src.window,
		maxBatchSize: src.maxBatchSize,
		urlLimit:     src.urlLimit,
		diag:         diag,
		buckets:      make(map[readBatchKey]*batchBucket),
	}
}

func (t *transport) sendTracked(ctx context.Context, c *call, accept string) (*http.Response, *reqCtl, error) {
	if t.inFlight == nil && t.readCache == nil {
		return t.send(ctx, c, accept)
	}
	mutating := isUnsafeMethod(c.method) && !isReadOnlyPostPath(c.path)
	var mutBody []byte
	if mutating {
		t.inFlight.invalidate()
		if t.readCache != nil {
			t.readCache.bumpWriteGen()
			if c.json != nil {
				mutBody, _ = marshalJSON(c.json)
			}
		}
	}
	resp, ctl, err := t.send(ctx, c, accept)
	if mutating && t.readCache != nil {
		shouldInvalidate := err == nil
		if !shouldInvalidate {
			var sdkErr *SdkError
			shouldInvalidate = errors.As(err, &sdkErr) && sdkErr.OutcomeUnknown
		}
		if shouldInvalidate {
			var optsHeaders http.Header
			if opts := requestOptionsFrom(ctx); opts != nil {
				optsHeaders = opts.Headers
			}
			scopeHash, _, _ := t.resolveCacheScope(ctx, optsHeaders, c.headers)
			if scopeHash != "" {
				t.readCache.invalidateMutation(context.WithoutCancel(ctx), scopeHash, c.method, c.path, mutBody)
			}
		}
	}
	return resp, ctl, err
}

func hasHeaderKey(h http.Header, canon string) bool {
	if len(h) == 0 {
		return false
	}
	for k := range h {
		if http.CanonicalHeaderKey(k) == canon {
			return true
		}
	}
	return false
}

func mergeExtraHeaders(optsHeaders, callHeaders http.Header) http.Header {
	if len(optsHeaders) == 0 && len(callHeaders) == 0 {
		return nil
	}
	out := make(http.Header, len(optsHeaders)+len(callHeaders))
	for k, v := range optsHeaders {
		out[http.CanonicalHeaderKey(k)] = v
	}
	for k, v := range callHeaders {
		out[http.CanonicalHeaderKey(k)] = v
	}
	return out
}

func (t *transport) resolveCacheScope(ctx context.Context, optsHeaders, callHeaders http.Header) (string, string, time.Time) {
	if t.readCache == nil {
		return "", "", time.Time{}
	}
	authKind := ""
	cred := ""
	switch {
	case hasHeaderKey(callHeaders, "Authorization"):
		authKind = "header"
		cred = strings.Join(callHeaders.Values("Authorization"), ",")
	case hasHeaderKey(optsHeaders, "Authorization"):
		authKind = "header"
		cred = strings.Join(optsHeaders.Values("Authorization"), ",")
	case t.cfg.hasAuth && !t.exclusive:
		authKind = "header"
		cred = strings.Join(t.cfg.headers["Authorization"], ",")
	default:
		if tc := t.token.Load(); tc != nil {
			if tc.raw == "" {
				return "", "", time.Time{}
			}
			authKind = "bearer"
			cred = tc.raw
		} else if t.exclusive {
			return "", "", time.Time{}
		} else if t.source != nil {
			tok := t.source.latest()
			if tok == "" && ctx != nil {
				b, err := t.bearer(ctx)
				if err != nil || b.raw == "" {
					return "", "", time.Time{}
				}
				tok = b.raw
			}
			if tok == "" {
				return "", "", time.Time{}
			}
			authKind = "bearer"
			cred = tok
		} else if t.apiKey != nil {
			if t.apiKey.raw == "" {
				return "", "", time.Time{}
			}
			authKind = "apikey"
			cred = t.apiKey.raw
		} else {
			return "", "", time.Time{}
		}
	}
	now := t.now()
	expired, maxExp, _ := inspectTokenExpiry(cred, now)
	if expired {
		return "", "", time.Time{}
	}
	scopeHash := t.readCache.deriveScopeHash(t.cfg.root, authKind, cred, t.cfg.headers)
	return scopeHash, cred, maxExp
}

func (t *transport) doReadWithCache(ctx context.Context, c *call, out any) (http.Header, int, error) {
	if t.readCache == nil && t.inFlight == nil {
		resp, ctl, err := t.send(ctx, c, mediaJSON)
		if err != nil {
			return nil, 0, err
		}
		if t.diagnostics != nil {
			t.diagnostics.recordReadRequestSent()
		}
		return t.finishJSONResponse(resp, ctl, c, out)
	}
	if ctx == nil {
		ctx = context.Background()
	}
	opts := requestOptionsFrom(ctx)
	var optsHeaders http.Header
	cacheMode := ReadCacheDefault
	if opts != nil {
		optsHeaders = opts.Headers
		if opts.CacheMode != "" {
			cacheMode = opts.CacheMode
		}
	}
	hasOverride := (t.cfg.hasAuth && !t.exclusive) || hasHeaderKey(optsHeaders, "Authorization") || hasHeaderKey(c.headers, "Authorization")
	hasExplicitINM := hasHeaderKey(optsHeaders, canonIfNoneMatch) || hasHeaderKey(c.headers, canonIfNoneMatch)
	hasExplicitBM := t.cfg.hasBookmark || hasHeaderKey(optsHeaders, canonBookmark) || hasHeaderKey(c.headers, canonBookmark)
	dbKey := c.dbKey
	if !c.dbKeySet {
		dbKey = fastDatabaseRouteKey(c.path)
	}
	activeBM := ""
	if t.cfg.forwardBookmarks && !t.cfg.hasBookmark && !t.bookmark.empty() && (c.notGlobal || !isGlobalRoute(c.path)) {
		activeBM = t.bookmark.activeFor(dbKey, t.now())
	}
	routeURL := buildURL("", c.path, c.query)
	varyHeaders := mergeExtraHeaders(optsHeaders, c.headers)
	canCache := t.readCache != nil && cacheMode != ReadCacheNoStore && !hasExplicitINM && !hasExplicitBM && activeBM == ""

	var (
		scopeHash  string
		maxExp     time.Time
		revalEntry *ReadCacheEntry
		writeGen   uint64
		authEpoch  uint64
	)
	if canCache {
		scopeHash, _, maxExp = t.resolveCacheScope(ctx, optsHeaders, c.headers)
		if scopeHash != "" {
			writeGen = t.readCache.currentWriteGen()
			authEpoch = t.readCache.currentAuthEpoch()
			res := t.readCache.lookupWithHeaders(ctx, scopeHash, routeURL, varyHeaders, cacheMode, t.now())
			if res.state == cacheStateHit && res.entry != nil {
				if res.stale && varyHeaders == nil {
					t.triggerBackgroundRevalidate(c, scopeHash, routeURL, res.entry, maxExp)
				}
				if err := decodeBody(res.entry.Body, http.StatusOK, out); err != nil {
					return nil, http.StatusOK, err
				}
				return http.Header{}, http.StatusOK, nil
			}
			if res.state == cacheStateRevalidate && res.entry != nil {
				revalEntry = res.entry
			}
		}
	}

	reqCall := c
	if revalEntry != nil && revalEntry.ETag != "" {
		cloned := *c
		hdrs := make(http.Header, len(c.headers)+1)
		for k, v := range c.headers {
			hdrs[k] = v
		}
		hdrs[canonIfNoneMatch] = []string{revalEntry.ETag}
		cloned.headers = hdrs
		allow := slices.Clone(c.allow)
		if !allowed(allow, http.StatusNotModified) {
			allow = append(allow, http.StatusNotModified)
		}
		cloned.allow = allow
		reqCall = &cloned
	}

	canCoalesce := t.inFlight != nil && t.source == nil && out != nil && cacheMode != ReadCacheNoStore && !hasOverride && !hasExplicitBM && activeBM == "" && revalEntry == nil
	if canCoalesce {
		key := t.inFlightKey(c.method, scopeHash, routeURL, varyHeaders)
		raw, err := t.inFlight.do(ctx, key, func(callCtx context.Context) ([]byte, error) {
			body, _, _, ferr := t.fetchRawGET(callCtx, reqCall)
			return body, ferr
		})
		if err != nil {
			return nil, 0, err
		}
		if err := decodeBody(raw, http.StatusOK, out); err != nil {
			return nil, http.StatusOK, err
		}
		return http.Header{}, http.StatusOK, nil
	}

	resp, ctl, err := t.send(ctx, reqCall, mediaJSON)
	if err != nil {
		return nil, 0, err
	}
	t.diagnostics.recordReadRequestSent()
	if revalEntry != nil && resp.StatusCode == http.StatusNotModified {
		resp.Body.Close()
		ctl.release()
		t.readCache.refreshOnNotModified(ctx, scopeHash, routeURL, revalEntry, resp.Header, maxExp, writeGen, authEpoch, t.now())
		if err := decodeBody(revalEntry.Body, http.StatusOK, out); err != nil {
			return nil, http.StatusNotModified, err
		}
		return resp.Header, http.StatusNotModified, nil
	}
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
	rawBytes := buf.Bytes()
	if scopeHash != "" && t.readCache != nil && cacheMode != ReadCacheNoStore {
		t.readCache.storeWithHeaders(ctx, scopeHash, routeURL, varyHeaders, bytes.Clone(rawBytes), resp.Header, maxExp, writeGen, authEpoch, t.now())
	}
	if err := decodeBody(rawBytes, resp.StatusCode, out); err != nil {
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

func (t *transport) fetchRawGET(ctx context.Context, c *call) ([]byte, int, http.Header, error) {
	opts := requestOptionsFrom(ctx)
	var optsHeaders http.Header
	cacheMode := ReadCacheDefault
	if opts != nil {
		optsHeaders = opts.Headers
		if opts.CacheMode != "" {
			cacheMode = opts.CacheMode
		}
	}
	var (
		scopeHash string
		maxExp    time.Time
		writeGen  uint64
		authEpoch uint64
	)
	if t.readCache != nil && cacheMode != ReadCacheNoStore {
		scopeHash, _, maxExp = t.resolveCacheScope(ctx, optsHeaders, c.headers)
		if scopeHash != "" {
			writeGen = t.readCache.currentWriteGen()
			authEpoch = t.readCache.currentAuthEpoch()
		}
	}
	resp, ctl, err := t.send(ctx, c, mediaJSON)
	if err != nil {
		return nil, 0, nil, err
	}
	t.diagnostics.recordReadRequestSent()
	if resp.StatusCode == http.StatusNotModified && allowed(c.allow, http.StatusNotModified) {
		resp.Body.Close()
		ctl.release()
		return nil, http.StatusNotModified, resp.Header, nil
	}
	if resp.StatusCode < 200 || resp.StatusCode > 299 {
		failure := t.errorResponse(resp, ctl, c.idempotent(), c.atomicWrite)
		if resp.Request != nil {
			failure.OriginHost = requestHost(resp.Request.URL)
		}
		ctl.release()
		return nil, resp.StatusCode, resp.Header, failure
	}
	buf, err := t.readBody(resp, ctl, 0)
	ctl.release()
	if err != nil {
		failure := rtSdkError(err)
		failure.ResponseHeadersReceived = true
		if resp.Request != nil {
			failure.OriginHost = requestHost(resp.Request.URL)
		}
		return nil, 0, resp.Header, failure.markOutcomeFor(c.idempotent(), c.atomicWrite)
	}
	raw := bytes.Clone(buf.Bytes())
	putBuffer(buf)
	if scopeHash != "" && t.readCache != nil && cacheMode != ReadCacheNoStore && !hasHeaderKey(optsHeaders, canonIfNoneMatch) && !hasHeaderKey(c.headers, canonIfNoneMatch) {
		routeURL := buildURL("", c.path, c.query)
		varyHeaders := mergeExtraHeaders(optsHeaders, c.headers)
		t.readCache.storeWithHeaders(ctx, scopeHash, routeURL, varyHeaders, raw, resp.Header, maxExp, writeGen, authEpoch, t.now())
	}
	return raw, resp.StatusCode, resp.Header, nil
}

func (t *transport) triggerBackgroundRevalidate(c *call, scopeHash, routeURL string, entry *ReadCacheEntry, maxExp time.Time) {
	baseCall := *c
	t.readCache.revalidateInBackground(scopeHash, routeURL, entry, maxExp, func(ctx context.Context, etag string) ([]byte, int, http.Header, error) {
		reqCall := baseCall
		hdrs := make(http.Header, len(baseCall.headers)+1)
		for k, v := range baseCall.headers {
			hdrs[k] = v
		}
		if etag != "" {
			hdrs[canonIfNoneMatch] = []string{etag}
		}
		reqCall.headers = hdrs
		allow := slices.Clone(baseCall.allow)
		if !allowed(allow, http.StatusNotModified) {
			allow = append(allow, http.StatusNotModified)
		}
		reqCall.allow = allow
		revalCtx := withNoStoreCache(ctx)
		return t.fetchRawGET(revalCtx, &reqCall)
	})
}

func (t *transport) inFlightKey(method, scopeHash, routeURL string, varyHeaders http.Header) string {
	var b strings.Builder
	b.Grow(len(method) + len(scopeHash) + len(routeURL) + 16)
	b.WriteString(method)
	b.WriteByte('\x00')
	b.WriteString(scopeHash)
	b.WriteByte('\x00')
	b.WriteString(routeURL)
	if fp := canonicalHeaderFingerprint(varyHeaders); fp != "" {
		b.WriteByte('\x00')
		b.WriteString(fp)
	}
	return b.String()
}

func shouldBatchGet[T any](c *Collection[T], ctx context.Context, id string) bool {
	if c.ref.t.readBatcher == nil || id == "" || c.ref.err != nil {
		return false
	}
	if opts := requestOptionsFrom(ctx); opts != nil {
		if opts.CacheMode == ReadCacheNoStore || len(opts.Headers) > 0 || opts.Timeout != 0 || opts.MaxAttempts != 0 {
			return false
		}
	}
	return true
}

func getBatched[T any](c *Collection[T], ctx context.Context, id string, opts *GetOptions) (*StoredDocument[T], error) {
	var includeKey, selectKey string
	if opts != nil {
		if len(opts.Include) > 0 {
			inc := slices.Clone(opts.Include)
			slices.Sort(inc)
			includeKey = joinComma(inc)
		}
		if len(opts.Select) > 0 {
			sel := slices.Clone(opts.Select)
			slices.Sort(sel)
			selectKey = joinComma(sel)
		}
	}
	bm := ""
	if c.ref.t.cfg.forwardBookmarks && !c.ref.t.cfg.hasBookmark && !isGlobalRoute(c.ref.base) {
		bm = c.ref.t.bookmark.activeFor(databaseRouteKey(c.ref.base), c.ref.t.now())
	}
	key := readBatchKey{
		collection: c.ref.base,
		includeKey: includeKey,
		selectKey:  selectKey,
		bookmark:   bm,
	}
	raw, err := c.ref.t.readBatcher.get(ctx, key, id, func(batchCtx context.Context, ids []string) (map[string]json.RawMessage, error) {
		return fetchBatchRaw(c, batchCtx, ids, opts)
	})
	if err != nil {
		return nil, err
	}
	out := new(StoredDocument[T])
	if err := decodeBody(raw, http.StatusOK, out); err != nil {
		return nil, err
	}
	return out, nil
}

func fetchBatchRaw[T any](c *Collection[T], ctx context.Context, ids []string, opts *GetOptions) (map[string]json.RawMessage, error) {
	if len(ids) == 1 {
		path, err := c.docPath(ids[0])
		if err != nil {
			return nil, err
		}
		cl := c.newCall(http.MethodGet, path)
		cl.readToken = true
		cl.readProject = c.db.projectID
		if opts != nil && (len(opts.Include) > 0 || len(opts.Select) > 0) {
			var q queryParams
			q.add("include", joinComma(opts.Include))
			q.add("select", joinComma(opts.Select))
			cl.query = &q
		}
		var raw json.RawMessage
		if err := c.ref.t.do(ctx, cl, &raw); err != nil {
			return nil, err
		}
		return map[string]json.RawMessage{ids[0]: raw}, nil
	}
	values := make([]any, len(ids))
	for i, id := range ids {
		values[i] = id
	}
	where := In("id", values)
	req := QueryRequest{
		Where:        &where,
		Limit:        Int(len(ids)),
		IncludeTotal: Bool(false),
	}
	if opts != nil {
		if len(opts.Select) > 0 {
			req.Select = opts.Select
		}
		if len(opts.Include) > 0 {
			req.Include = make([]IncludeSpec, len(opts.Include))
			for i, rel := range opts.Include {
				req.Include[i] = IncludeSpec{Relation: rel}
			}
		}
	}
	var page struct {
		Items []json.RawMessage `json:"items"`
	}
	q, ok, err := buildCanonicalQueryParams(&req)
	if err != nil {
		return nil, err
	}
	if ok {
		path, err := c.ref.sub("documents")
		if err != nil {
			return nil, err
		}
		if err := c.ref.t.do(ctx, &call{method: http.MethodGet, path: path, query: q, readToken: true, readProject: c.db.projectID}, &page); err != nil {
			return nil, err
		}
	} else {
		path, err := c.ref.sub("query")
		if err != nil {
			return nil, err
		}
		body, err := req.AppendJSON(make([]byte, 0, 256))
		if err != nil {
			return nil, invalidRequestError("Failed to encode request body: "+err.Error(), err)
		}
		if err := c.ref.t.do(ctx, &call{method: http.MethodPost, path: path, json: json.RawMessage(body), idem: true}, &page); err != nil {
			return nil, err
		}
	}
	out := make(map[string]json.RawMessage, len(page.Items))
	for _, item := range page.Items {
		var head struct {
			ID string `json:"id"`
		}
		if json.Unmarshal(item, &head) == nil && head.ID != "" {
			out[head.ID] = item
		}
	}
	return out, nil
}
