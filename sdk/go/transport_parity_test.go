package terrascale

import (
	"bytes"
	"context"
	"encoding/base64"
	"errors"
	"fmt"
	"io"
	"net/http"
	"net/http/httptest"
	"net/url"
	"strings"
	"sync"
	"sync/atomic"
	"syscall"
	"testing"
	"time"
)

type roundTripFunc func(*http.Request) (*http.Response, error)

func (f roundTripFunc) RoundTrip(r *http.Request) (*http.Response, error) { return f(r) }

type failingReader struct {
	data []byte
	done bool
	err  error
}

func (f *failingReader) Read(p []byte) (int, error) {
	if !f.done {
		f.done = true
		n := copy(p, f.data)
		return n, f.err
	}
	return 0, f.err
}

func (f *failingReader) Close() error { return nil }

func makeTestReadToken(projectID string, exp int64, sig string) string {
	payload := fmt.Sprintf(`{"p":%q,"s":"read","exp":%d}`, projectID, exp)
	return "v0." + base64.RawURLEncoding.EncodeToString([]byte(payload)) + "." + sig
}

func TestRedirectSecurityAndLimits(t *testing.T) {
	if maxRedirects != 50 {
		t.Fatalf("maxRedirects = %d, want 50", maxRedirects)
	}
	client := guardRedirects(&http.Client{})

	httpsReq, _ := http.NewRequest(http.MethodGet, "https://example.com/a", nil)
	httpsReq.Header.Set("Authorization", "Bearer secret")
	httpReq, _ := http.NewRequest(http.MethodGet, "http://example.com/b", nil)
	httpReq.Header.Set("Authorization", "Bearer secret")
	if err := client.CheckRedirect(httpReq, []*http.Request{httpsReq}); err == nil {
		t.Fatal("expected https->http downgrade to be blocked")
	}
	if got := httpReq.Header.Get("Authorization"); got != "" {
		t.Fatalf("expected Authorization stripped on downgrade, got %q", got)
	}

	portReq, _ := http.NewRequest(http.MethodGet, "https://example.com:8443/b", nil)
	portReq.Header.Set("Authorization", "Bearer secret")
	if err := client.CheckRedirect(portReq, []*http.Request{httpsReq}); err != nil {
		t.Fatalf("unexpected error on port change: %v", err)
	}
	if got := portReq.Header.Get("Authorization"); got != "" {
		t.Fatalf("expected Authorization stripped on port change, got %q", got)
	}

	sameReq, _ := http.NewRequest(http.MethodGet, "https://example.com:443/b", nil)
	sameReq.Header.Set("Authorization", "Bearer secret")
	if err := client.CheckRedirect(sameReq, []*http.Request{httpsReq}); err != nil {
		t.Fatalf("unexpected error on same origin: %v", err)
	}
	if got := sameReq.Header.Get("Authorization"); got != "Bearer secret" {
		t.Fatalf("expected Authorization kept on default port same origin, got %q", got)
	}

	via := make([]*http.Request, 49)
	for i := range via {
		via[i] = httpsReq
	}
	if err := client.CheckRedirect(sameReq, via); err != nil {
		t.Fatalf("expected 49 hops to be allowed, got %v", err)
	}
	via = append(via, httpsReq)
	if err := client.CheckRedirect(sameReq, via); err == nil {
		t.Fatal("expected 50th hop to fail")
	}

	resp := &http.Response{
		StatusCode: http.StatusTemporaryRedirect,
		Header:     http.Header{canonRequestID: {"req-redir-1"}, "Location": {"https://other.example/x"}},
	}
	err := redirectError(resp, "/x")
	if err.RequestID != "req-redir-1" {
		t.Fatalf("RequestID = %q, want req-redir-1", err.RequestID)
	}
}

func TestReadTokenDefaultAuthOverrideAndEpoch(t *testing.T) {
	exp := time.Now().Unix() + 3600
	rtGood := makeTestReadToken("proj1", exp, "siggood")
	rtBad := "not-a-read-token"
	var gotAuth []string
	var clientRef *Client
	var step atomic.Int32

	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		gotAuth = append(gotAuth, r.Header.Get("Authorization"))
		n := step.Add(1)
		if n == 1 {
			w.Header().Add(HeaderReadToken, rtBad)
			w.Header().Add(HeaderReadToken, rtGood)
		}
		if n == 3 {
			clientRef.SetToken("user-2")
			w.Header().Set(HeaderReadToken, makeTestReadToken("proj1", exp, "stale"))
		}
		w.Header().Set("Content-Type", "application/json")
		_, _ = w.Write([]byte(`{"ok":true}`))
	}))
	defer srv.Close()

	var err error
	clientRef, err = NewClient(ClientOptions{
		URL:     srv.URL,
		Headers: http.Header{"Authorization": {"Bearer fixed-header"}},
	})
	if err != nil {
		t.Fatal(err)
	}
	for range 2 {
		var out map[string]any
		if err := clientRef.t.do(t.Context(), &call{method: http.MethodGet, path: "/databases/db1/collections/c/documents/1", readToken: true}, &out); err != nil {
			t.Fatal(err)
		}
	}
	if gotAuth[0] != "Bearer fixed-header" || gotAuth[1] != "Bearer fixed-header" {
		t.Fatalf("default Authorization overridden: %q", gotAuth)
	}
	if !clientRef.t.readTokens.empty() {
		t.Fatal("read tokens must not be cached when default Authorization header is set")
	}

	step.Store(0)
	gotAuth = nil
	clientRef, err = NewClient(ClientOptions{URL: srv.URL, Token: "user-1"})
	if err != nil {
		t.Fatal(err)
	}
	for range 4 {
		var out map[string]any
		if err := clientRef.t.do(t.Context(), &call{method: http.MethodGet, path: "/databases/db1/collections/c/documents/1", readToken: true}, &out); err != nil {
			t.Fatal(err)
		}
	}
	if gotAuth[0] != "Bearer user-1" || gotAuth[1] != "Bearer "+rtGood {
		t.Fatalf("expected multi-header read token observe, got %q", gotAuth)
	}
	if gotAuth[3] != "Bearer user-2" {
		t.Fatalf("expected stale read token ignored after authEpoch bump, got %q", gotAuth)
	}

	hc := &http.Client{Transport: roundTripFunc(func(req *http.Request) (*http.Response, error) {
		return &http.Response{
			StatusCode: http.StatusTemporaryRedirect,
			Header:     http.Header{canonReadToken: {makeTestReadToken("p", exp, "redir")}},
			Body:       io.NopCloser(strings.NewReader("")),
			Request:    req,
		}, nil
	})}
	c3, _ := NewClient(ClientOptions{URL: "http://example.local", Token: "t", HTTPClient: hc})
	_ = c3.t.do(t.Context(), &call{method: http.MethodGet, path: "/databases/db1/collections/c/documents/1", readToken: true, allow: []int{307}}, nil)
	if !c3.t.readTokens.empty() {
		t.Fatal("307 must not populate read token cache")
	}
}

func TestAffinityUnsafeOnlyAndRejectCRLF(t *testing.T) {
	future := time.Now().Unix() + 300
	if _, ok := parseAffinity(fmt.Sprintf("us-east-1.%d\r\nX: y", future)); ok {
		t.Fatal("expected CRLF affinity to be rejected")
	}
	if _, ok := parseAffinity(fmt.Sprintf("us-east-1\n.%d", future)); ok {
		t.Fatal("expected LF affinity to be rejected")
	}
	if _, ok := parseAffinity(fmt.Sprintf("us-east-1\x00.%d", future)); ok {
		t.Fatal("expected NUL affinity to be rejected")
	}
	good := fmt.Sprintf("gru.%d", future)
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set(HeaderAffinity, good)
		w.Header().Set("Content-Type", "application/json")
		_, _ = w.Write([]byte(`{"ok":true}`))
	}))
	defer srv.Close()

	c, err := NewClient(ClientOptions{URL: srv.URL})
	if err != nil {
		t.Fatal(err)
	}
	var out map[string]any
	if err := c.t.do(t.Context(), &call{method: http.MethodGet, path: "/databases/db1/info"}, &out); err != nil {
		t.Fatal(err)
	}
	if !c.t.affinity.empty() {
		t.Fatal("GET must not record X-TerraScale-Affinity")
	}
	if err := c.t.do(t.Context(), &call{method: http.MethodPost, path: "/databases/db1/info"}, &out); err != nil {
		t.Fatal(err)
	}
	if c.t.affinity.empty() {
		t.Fatal("POST must record X-TerraScale-Affinity")
	}
}

func TestRegionHint5xxAndCooldown(t *testing.T) {
	now := time.Date(2026, 12, 29, 12, 0, 0, 0, time.UTC)
	cache := newRegionHintCache("https://api.example.com", map[string]string{"gru": "https://gru.example.com"})
	cache.observe("/db1", "gru", now)
	if got := cache.get("/db1", now); got != "https://gru.example.com" {
		t.Fatalf("got %q, want gru origin", got)
	}
	cache.markFailed("/db1", "https://gru.example.com", now)
	if got := cache.get("/db1", now.Add(time.Second)); got != "" {
		t.Fatalf("expected evicted origin, got %q", got)
	}
	cache.observe("/db1", "gru", now.Add(30*time.Second))
	if got := cache.get("/db1", now.Add(31*time.Second)); got != "" {
		t.Fatalf("expected cooldown to block re-pin, got %q", got)
	}
	cache.observe("/db1", "gru", now.Add(61*time.Second))
	if got := cache.get("/db1", now.Add(62*time.Second)); got != "https://gru.example.com" {
		t.Fatalf("expected origin re-pinned after cooldown, got %q", got)
	}

	var calls int
	hc := &http.Client{Transport: roundTripFunc(func(req *http.Request) (*http.Response, error) {
		calls++
		return &http.Response{
			StatusCode: http.StatusServiceUnavailable,
			Header:     http.Header{canonRegions: {"gru"}, "Content-Type": {"application/json"}},
			Body:       io.NopCloser(strings.NewReader(`{"code":"service_unavailable","message":"busy"}`)),
			Request:    req,
		}, nil
	})}
	c, err := NewClient(ClientOptions{
		URL:         "https://api.example.com",
		RegionURLs:  map[string]string{"gru": "https://gru.example.com"},
		HTTPClient:  hc,
		MaxAttempts: 1,
	})
	if err != nil {
		t.Fatal(err)
	}
	_ = c.t.do(t.Context(), &call{method: http.MethodGet, path: "/databases/db1/info"}, nil)
	if !c.t.regionHints.empty() {
		t.Fatal("5xx must not record X-TerraScale-Regions")
	}
}

func TestPinFallbackRespectsMaxAttempts(t *testing.T) {
	var hosts []string
	hc := &http.Client{Transport: roundTripFunc(func(req *http.Request) (*http.Response, error) {
		hosts = append(hosts, req.URL.Host)
		return &http.Response{
			StatusCode: http.StatusServiceUnavailable,
			Header:     http.Header{"Content-Type": {"application/json"}},
			Body:       io.NopCloser(strings.NewReader(`{"code":"service_unavailable","message":"down"}`)),
			Request:    req,
		}, nil
	})}
	c1, err := NewClient(ClientOptions{
		URL:         "https://api.example.com",
		RegionURLs:  map[string]string{"gru": "https://gru.example.com"},
		HTTPClient:  hc,
		MaxAttempts: 1,
	})
	if err != nil {
		t.Fatal(err)
	}
	c1.t.regionHints.observe("/db1", "gru", time.Now())
	_ = c1.t.do(t.Context(), &call{method: http.MethodGet, path: "/databases/db1/info"}, nil)
	if len(hosts) != 1 || hosts[0] != "gru.example.com" {
		t.Fatalf("MaxAttempts=1 must not fallback; got hosts %v", hosts)
	}

	hosts = nil
	c2, err := NewClient(ClientOptions{
		URL:         "https://api.example.com",
		RegionURLs:  map[string]string{"gru": "https://gru.example.com"},
		HTTPClient:  hc,
		MaxAttempts: 2,
	})
	if err != nil {
		t.Fatal(err)
	}
	c2.t.regionHints.observe("/db1", "gru", time.Now())
	_ = c2.t.do(t.Context(), &call{method: http.MethodGet, path: "/databases/db1/info"}, nil)
	if len(hosts) != 2 || hosts[0] != "gru.example.com" || hosts[1] != "api.example.com" {
		t.Fatalf("MaxAttempts=2 expected [gru.example.com api.example.com], got %v", hosts)
	}
}

func TestNestedErrorParsingAndEnrichment(t *testing.T) {
	body := `{"error":{"code":"invalid_query","detail":"bad filter","requestId":"req-inner","operation":{"index":3,"collection":"orders","id":"o9"},"databases":["db_a","db_b"]}}`
	resp := &http.Response{
		StatusCode: http.StatusBadRequest,
		Header:     http.Header{"Content-Type": {"application/json"}},
	}
	err := httpError(resp, []byte(body))
	if err.Code != CodeInvalidQuery || err.Message != "bad filter" || err.RequestID != "req-inner" {
		t.Fatalf("unexpected error fields: code=%q msg=%q reqID=%q", err.Code, err.Message, err.RequestID)
	}
	if err.Operation == nil || err.Operation.Index != 3 || err.Operation.Collection != "orders" || err.Operation.ID != "o9" {
		t.Fatalf("unexpected operation: %+v", err.Operation)
	}
	if len(err.Databases) != 2 || err.Databases[0] != "db_a" || err.Databases[1] != "db_b" {
		t.Fatalf("unexpected databases: %v", err.Databases)
	}

	exp := DownloadedExport{}
	formatted := fmt.Sprintf("%+v", exp)
	if !strings.HasPrefix(formatted, "DownloadedExport{") {
		t.Fatalf("unexpected DownloadedExport format: %q", formatted)
	}
}

func TestPartialErrorBodyPreserved(t *testing.T) {
	hc := &http.Client{Transport: roundTripFunc(func(req *http.Request) (*http.Response, error) {
		return &http.Response{
			StatusCode: http.StatusTooManyRequests,
			Header:     http.Header{HeaderRetryAfter: {"7"}, "Content-Type": {"application/json"}},
			Body: &failingReader{
				data: []byte(`{"code":"rate_limited","message":"slow`),
				err:  errors.New("connection reset"),
			},
			Request: req,
		}, nil
	})}
	c, err := NewClient(ClientOptions{URL: "https://user:pass@api.example.com:8443/prefix", HTTPClient: hc, MaxAttempts: 1})
	if err != nil {
		t.Fatal(err)
	}
	callErr := c.t.do(t.Context(), &call{method: http.MethodGet, path: "/databases/d/info"}, nil)
	sdkErr, ok := AsSdkError(callErr)
	if !ok {
		t.Fatalf("expected *SdkError, got %v", callErr)
	}
	if sdkErr.Kind != KindHTTP || sdkErr.Status != http.StatusTooManyRequests || !sdkErr.HasRetryAfter || sdkErr.RetryAfterSeconds != 7 {
		t.Fatalf("HTTP error masked: %+v", sdkErr)
	}
	if !bytes.Contains(sdkErr.Body, []byte("rate_limited")) {
		t.Fatalf("expected partial body kept, got %q", string(sdkErr.Body))
	}
	if !sdkErr.ResponseHeadersReceived || sdkErr.OriginHost != "api.example.com" || sdkErr.Elapsed < 0 {
		t.Fatalf("unexpected enrichment: headers=%v host=%q elapsed=%v", sdkErr.ResponseHeadersReceived, sdkErr.OriginHost, sdkErr.Elapsed)
	}
}

func TestAuthRetryChecksContextAndDeadline(t *testing.T) {
	var refreshed atomic.Bool
	var attempts atomic.Int32
	ctx, cancel := context.WithCancel(t.Context())
	hc := &http.Client{Transport: roundTripFunc(func(req *http.Request) (*http.Response, error) {
		attempts.Add(1)
		cancel()
		return &http.Response{
			StatusCode: http.StatusUnauthorized,
			Header:     http.Header{"Content-Type": {"application/json"}},
			Body:       io.NopCloser(strings.NewReader(`{"code":"unauthorized"}`)),
			Request:    req,
		}, nil
	})}
	c, err := NewClient(ClientOptions{
		URL:        "https://api.example.com",
		HTTPClient: hc,
		TokenProvider: func(context.Context, TokenRequest) (string, error) {
			if refreshed.Swap(true) {
				return "tok2", nil
			}
			return "tok1", nil
		},
	})
	if err != nil {
		t.Fatal(err)
	}
	_ = c.t.do(ctx, &call{method: http.MethodGet, path: "/databases/d/info"}, nil)
	if attempts.Load() != 1 {
		t.Fatalf("expected 1 attempt when ctx cancelled during 401, got %d", attempts.Load())
	}
}

func TestBookmarksTTLStatusGlobalRoutesAndClone(t *testing.T) {
	var mu sync.Mutex
	now := time.Date(2026, 12, 29, 12, 0, 0, 0, time.UTC)
	clock := func() time.Time {
		mu.Lock()
		defer mu.Unlock()
		return now
	}
	advance := func(d time.Duration) {
		mu.Lock()
		now = now.Add(d)
		mu.Unlock()
	}

	var seenBM []string
	var seenPaths []string
	hc := &http.Client{Transport: roundTripFunc(func(req *http.Request) (*http.Response, error) {
		seenPaths = append(seenPaths, req.URL.Path)
		seenBM = append(seenBM, req.Header.Get(HeaderBookmark))
		return &http.Response{
			StatusCode: http.StatusOK,
			Header: http.Header{
				canonBookmarkStatus: {"caught_up"},
				canonBookmark:       {"n1:10:1000"},
				"Content-Type":      {"application/json"},
			},
			Body:    io.NopCloser(strings.NewReader(`{"ok":true}`)),
			Request: req,
		}, nil
	})}
	c, err := NewClient(ClientOptions{
		URL:         "https://api.example.com",
		HTTPClient:  hc,
		BookmarkTTL: 5 * time.Second,
		Now:         clock,
	})
	if err != nil {
		t.Fatal(err)
	}
	var out map[string]any
	if err := c.t.do(t.Context(), &call{method: http.MethodGet, path: "/databases/db1/info"}, &out); err != nil {
		t.Fatal(err)
	}
	if c.LastBookmarkStatus() != "caught_up" {
		t.Fatalf("LastBookmarkStatus = %q, want caught_up", c.LastBookmarkStatus())
	}
	if !c.CausalBookmark().Reached("n1:5:1000") {
		t.Fatal("expected bookmark reached before TTL")
	}
	for _, global := range []string{"/discovery", "/health", "/ready", "/regions"} {
		_ = c.t.do(t.Context(), &call{method: http.MethodGet, path: global}, &out)
	}
	for i := 1; i <= 4; i++ {
		if seenBM[i] != "" {
			t.Fatalf("global route %s forwarded bookmark %q", seenPaths[i], seenBM[i])
		}
	}

	cTok := c.WithToken("tok")
	if got := cTok.CausalBookmark().activeFor("/db1", clock()); got != "n1:10:1000" {
		t.Fatalf("WithToken lost scoped bookmark: %q", got)
	}
	cHdr := c.WithHeaders(http.Header{"X-Test": {"1"}})
	if got := cHdr.CausalBookmark().activeFor("/db1", clock()); got != "n1:10:1000" {
		t.Fatalf("WithHeaders lost scoped bookmark: %q", got)
	}
	cOpts := c.WithRequestOptions(RequestOptions{MaxAttempts: 1})
	if got := cOpts.CausalBookmark().activeFor("/db1", clock()); got != "n1:10:1000" {
		t.Fatalf("WithRequestOptions lost scoped bookmark: %q", got)
	}

	advance(6 * time.Second)
	if c.CausalBookmark().Reached("n1:5:1000") {
		t.Fatal("expected Reached to return false after TTL expiry")
	}
}

func TestCredentialValidation(t *testing.T) {
	for _, bad := range []string{"a\rb", "a\nb", "a\x00b", "tok\u0100"} {
		if _, err := NewClient(ClientOptions{URL: "https://api.example.com", APIKey: bad}); ErrorCode(err) != CodeInvalidRequest {
			t.Fatalf("APIKey %q: got code %q, want %q", bad, ErrorCode(err), CodeInvalidRequest)
		}
		if _, err := NewClient(ClientOptions{URL: "https://api.example.com", Token: bad}); ErrorCode(err) != CodeInvalidRequest {
			t.Fatalf("Token %q: got code %q, want %q", bad, ErrorCode(err), CodeInvalidRequest)
		}
		c, err := NewClient(ClientOptions{
			URL: "https://api.example.com",
			TokenProvider: func(context.Context, TokenRequest) (string, error) {
				return bad, nil
			},
		})
		if err != nil {
			t.Fatal(err)
		}
		if err := c.t.do(t.Context(), &call{method: http.MethodGet, path: "/health"}, nil); ErrorCode(err) != CodeTokenUnavailable {
			t.Fatalf("TokenProvider %q: got code %q, want %q", bad, ErrorCode(err), CodeTokenUnavailable)
		}
	}
}

func TestSocketResetImmediateRetryAndOutcomeRules(t *testing.T) {
	if !isSocketReset(syscall.ECONNRESET, false) {
		t.Fatal("expected ECONNRESET to be socket reset")
	}
	if !isSocketReset(io.EOF, true) || !isSocketReset(io.ErrUnexpectedEOF, true) {
		t.Fatal("expected EOF on reused conn to be socket reset")
	}
	if isSocketReset(io.EOF, false) {
		t.Fatal("expected EOF on fresh conn not to be socket reset")
	}
	ctl := &reqCtl{parent: t.Context(), ctx: t.Context(), attempts: 3}
	netErr := networkError(syscall.ECONNRESET)
	delay, ok := ctl.retryWait(netErr, 1, true, false, true)
	if !ok || delay != 0 {
		t.Fatalf("expected immediate retry on attempt 1 socket reset, got ok=%v delay=%v", ok, delay)
	}

	busy503 := NewSdkError(KindHTTP, CodeFunctionsBusy, "busy", http.StatusServiceUnavailable, nil)
	busy503.markOutcome(false)
	if busy503.OutcomeUnknown {
		t.Fatal("503 functions_busy must not mark OutcomeUnknown")
	}
	fnUnknown := NewSdkError(KindHTTP, CodeFunctionOutcomeUnknown, "unknown", http.StatusInternalServerError, nil)
	fnUnknown.markOutcome(true)
	if !fnUnknown.OutcomeUnknown || fnUnknown.Retryable() {
		t.Fatal("function_outcome_unknown must mark OutcomeUnknown and not be retryable")
	}
	for _, e := range []*SdkError{
		NewSdkError(KindParse, CodeParseError, "bad", 200, nil),
		NewSdkError(KindAborted, CodeAborted, "abort", 0, nil),
		NewSdkError(KindHTTP, CodeTimeout, "408", http.StatusRequestTimeout, nil),
		NewSdkError(KindHTTP, CodeInternalError, "500", http.StatusInternalServerError, nil),
	} {
		e.markOutcomeFor(true, true)
		if !e.OutcomeUnknown || e.Retryable() {
			t.Fatalf("atomicWrite %s/%d must mark OutcomeUnknown and non-retryable", e.Kind, e.Status)
		}
	}
	for _, code := range []string{CodeHostingDisabled, CodeEmailUnavailable, CodeWebhooksUnavailable} {
		if !neverRetryable(code) {
			t.Fatalf("%s must be neverRetryable", code)
		}
	}
	if !streamReconnectable(NewSdkError(KindHTTP, CodeHTTPError, "early", http.StatusTooEarly, nil)) {
		t.Fatal("425 must be streamReconnectable")
	}
	wireNo := &SdkError{Kind: KindHTTP, Status: http.StatusServiceUnavailable, wire: true, wireRetryable: false}
	if streamReconnectable(wireNo) {
		t.Fatal("wireRetryable=false must prevent streamReconnectable")
	}

	cancelCtx, cancel := context.WithCancelCause(t.Context())
	defer cancel(nil)
	w := newProgressWatch(120*time.Millisecond, cancel)
	defer w.stop()
	time.Sleep(60 * time.Millisecond)
	w.reset()
	time.Sleep(80 * time.Millisecond)
	if cancelCtx.Err() != nil {
		t.Fatalf("progressWatch.reset failed to extend deadline: %v", cancelCtx.Err())
	}
	u, _ := url.Parse("https://user:pass@API.Example.COM:8443/p?q=1")
	if got := requestHost(u); got != "api.example.com" {
		t.Fatalf("requestHost = %q, want api.example.com", got)
	}
}
