package terrascale

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"
)

func testClient(t *testing.T, url string) *Client {
	t.Helper()
	c, err := NewClient(ClientOptions{
		URL:         url,
		APIKey:      "test-key",
		MaxAttempts: 4,
	})
	if err != nil {
		t.Fatalf("NewClient: %v", err)
	}
	return c
}

func TestLiveStoreResetDigestMismatchAndTrust(t *testing.T) {
	store := newLiveStore(liveStoreOptions{Name: "q1", Collection: "items", Kind: LiveKindQuery})
	wm := &LiveWatermark{E: "1", N: "n1", S: "1", VV: map[string]json.Number{"n1": "1"}}
	resetBad := &deltaWire{
		D:     "WRONGDIGEST",
		Reset: true,
		Put: deltaRows{present: true, ok: true, v: []liveWireRow{
			{ID: "a", H: "h1", CreatedAt: "2026-01-01T00:00:00Z", UpdatedAt: "2026-01-01T00:00:00Z", Data: Document{"v": float64(1)}},
		}},
	}
	if got := store.applyWire(resetBad, wm, true); got != liveDeltaApplied {
		t.Fatalf("reset with bad digest: got %v, want %v", got, liveDeltaApplied)
	}
	if store.digestTrusted {
		t.Fatalf("expected digestTrusted=false after mismatched reset")
	}
	chgUntrusted := &deltaWire{
		D: "STILLWRONG",
		Chg: deltaChanges{present: true, ok: true, v: []liveWireChange{
			{ID: "a", Hash: "h2", Ops: []liveWireFieldOp{{Op: liveFieldSet, Path: []string{"data", "v"}, Value: float64(2)}}},
		}},
	}
	if got := store.applyWire(chgUntrusted, wm, true); got != liveDeltaApplied {
		t.Fatalf("delta while untrusted: got %v, want %v", got, liveDeltaApplied)
	}
	var expected [liveDigestLen]byte
	digestInto(nil, []string{"a"}, map[string]string{"a": "h2"}, &expected)
	resetGood := &deltaWire{
		D:     deltaText(expected[:]),
		Reset: true,
		Put: deltaRows{present: true, ok: true, v: []liveWireRow{
			{ID: "a", H: "h2", CreatedAt: "2026-01-01T00:00:00Z", UpdatedAt: "2026-01-01T00:00:00Z", Data: Document{"v": float64(2)}},
		}},
	}
	if got := store.applyWire(resetGood, wm, true); got != liveDeltaApplied {
		t.Fatalf("reset with valid digest: got %v, want %v", got, liveDeltaApplied)
	}
	if !store.digestTrusted {
		t.Fatalf("expected digestTrusted=true after matching reset")
	}
	chgBadTrusted := &deltaWire{
		D: "BADAGAIN",
		Chg: deltaChanges{present: true, ok: true, v: []liveWireChange{
			{ID: "a", Hash: "h3", Ops: []liveWireFieldOp{{Op: liveFieldSet, Path: []string{"data", "v"}, Value: float64(3)}}},
		}},
	}
	if got := store.applyWire(chgBadTrusted, wm, true); got != liveDeltaDigest {
		t.Fatalf("delta with bad digest while trusted: got %v, want %v", got, liveDeltaDigest)
	}
}

func assertStorePositions(t *testing.T, s *liveStore) {
	t.Helper()
	if len(s.order) != len(s.server) {
		t.Fatalf("order len %d != server len %d", len(s.order), len(s.server))
	}
	for i, n := range s.order {
		if n.pos != i {
			t.Fatalf("node %s has pos=%d, want %d", n.id, n.pos, i)
		}
		if s.server[i] != n.row {
			t.Fatalf("server[%d] mismatch for node %s", i, n.id)
		}
	}
}

func TestLiveStoreCutAndPlacePositions(t *testing.T) {
	store := newLiveStore(liveStoreOptions{Name: "q1", Collection: "items", Kind: LiveKindQuery})
	rows := make([]liveWireRow, 10)
	for i := range rows {
		rows[i] = liveWireRow{
			ID:        fmt.Sprintf("id-%d", i),
			H:         fmt.Sprintf("h-%d", i),
			CreatedAt: "2026-01-01T00:00:00Z",
			UpdatedAt: "2026-01-01T00:00:00Z",
			Data:      Document{"i": float64(i)},
		}
	}
	u := liveUndo{reset: true}
	store.put(rows, nil, &u)
	assertStorePositions(t, store)

	store.remove([]string{"id-0", "id-4", "id-9"}, &u)
	assertStorePositions(t, store)

	front := "id-1"
	after := "id-6"
	if !store.move([]liveWireMove{{ID: "id-8", AfterID: nil}, {ID: "id-2", AfterID: &after}, {ID: "id-5", AfterID: &front}}) {
		t.Fatalf("move failed")
	}
	assertStorePositions(t, store)

	n0 := &liveNode{id: "x", row: &LiveRow{StoredDocument: StoredDocument[Document]{ID: "x"}}}
	store.rows["x"] = n0
	store.place(n0, 2)
	assertStorePositions(t, store)

	store.cut(1)
	assertStorePositions(t, store)
}

type chunkAfterDelayReader struct {
	chunks []string
	delay  time.Duration
	idx    int
}

func (r *chunkAfterDelayReader) Read(p []byte) (int, error) {
	if r.idx >= len(r.chunks) {
		return 0, io.EOF
	}
	if r.delay > 0 {
		time.Sleep(r.delay)
	}
	n := copy(p, r.chunks[r.idx])
	r.idx++
	return n, nil
}

func TestSSEIdleGuardConcurrentReadTimeout(t *testing.T) {
	for i := 0; i < 40; i++ {
		var canceled atomic.Bool
		guard := newSSEIdleGuard(10*time.Millisecond, func() { canceled.Store(true) })
		parser := &sseParser{}
		r := &chunkAfterDelayReader{
			chunks: []string{"data: hello\n\n"},
			delay:  5 * time.Millisecond,
		}
		var got []string
		err := pumpSSE(context.Background(), r, parser, guard, func(ev sseEvent) bool {
			got = append(got, ev.Data)
			return true
		})
		if err != nil && !errors.Is(err, io.EOF) && !errors.Is(err, errSSEIdle) {
			t.Fatalf("unexpected error: %v", err)
		}
		if len(got) != 1 || got[0] != "hello" {
			t.Fatalf("iteration %d: valid event lost (got=%v, err=%v, canceled=%v)", i, got, err, canceled.Load())
		}
	}
	var wg sync.WaitGroup
	var fired atomic.Int64
	g := newSSEIdleGuard(2*time.Millisecond, func() { fired.Add(1) })
	for i := 0; i < 8; i++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			for j := 0; j < 25; j++ {
				g.arm()
				time.Sleep(time.Millisecond)
				_ = g.disarm()
				_ = g.idled()
			}
		}()
	}
	wg.Wait()
}

func TestRealtimeInvalidLastEventIDSkippedAndValidSent(t *testing.T) {
	var seenMu sync.Mutex
	var seenHeaders []string
	var hits atomic.Int32
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		seenMu.Lock()
		seenHeaders = append(seenHeaders, r.Header.Get(HeaderLastEventID))
		seenMu.Unlock()
		n := hits.Add(1)
		w.Header().Set("Content-Type", "text/event-stream")
		flusher, _ := w.(http.Flusher)
		if n == 1 {
			fmt.Fprint(w, "id: good-1\nevent: insert\ndata: {\"eventType\":\"insert\",\"documentId\":\"d1\",\"document\":{\"name\":\"a\"}}\n\n")
			flusher.Flush()
			return
		}
		fmt.Fprint(w, "id: good-2\nevent: insert\ndata: {\"eventType\":\"insert\",\"documentId\":\"d2\",\"document\":{\"name\":\"b\"}}\n\n")
		flusher.Flush()
	}))
	defer srv.Close()

	client := testClient(t, srv.URL)
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	reconnect := true
	maxAtt := 1
	sub, err := client.DB("app").Collection("items").Subscribe(ctx, &SubscribeOptions{
		LastEventID:          "bad\r\nid\x00",
		Reconnect:            &reconnect,
		MaxReconnectAttempts: &maxAtt,
		ReconnectDelay:       time.Millisecond,
	})
	if err != nil {
		t.Fatalf("Subscribe: %v", err)
	}
	var ids []string
	for ev, evErr := range sub.Events() {
		if evErr != nil {
			break
		}
		ids = append(ids, ev.DocumentID)
		if len(ids) == 2 {
			cancel()
		}
	}
	seenMu.Lock()
	defer seenMu.Unlock()
	if len(seenHeaders) < 2 {
		t.Fatalf("expected at least 2 requests, got %d (%v)", len(seenHeaders), seenHeaders)
	}
	if seenHeaders[0] != "" {
		t.Fatalf("invalid Last-Event-ID was sent: %q", seenHeaders[0])
	}
	if seenHeaders[1] != "good-1" {
		t.Fatalf("expected valid Last-Event-ID good-1 on reconnect, got %q", seenHeaders[1])
	}
}

func TestRealtimeReconnectFalseSingleTransportAttempt(t *testing.T) {
	var hits atomic.Int32
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		hits.Add(1)
		w.Header().Set("Content-Type", "application/json")
		w.WriteHeader(http.StatusServiceUnavailable)
		fmt.Fprint(w, `{"code":"service_unavailable","message":"down"}`)
	}))
	defer srv.Close()

	client := testClient(t, srv.URL)
	reconnect := false
	sub, err := client.DB("app").Collection("items").Subscribe(context.Background(), &SubscribeOptions{
		Reconnect: &reconnect,
	})
	if err != nil {
		t.Fatalf("Subscribe: %v", err)
	}
	var gotErr error
	for _, evErr := range sub.Events() {
		gotErr = evErr
	}
	if gotErr == nil {
		t.Fatalf("expected error")
	}
	if got := hits.Load(); got != 1 {
		t.Fatalf("expected 1 transport attempt with Reconnect=false, got %d", got)
	}
}

func TestRealtimeReadyOnOpenAndDeserializationError(t *testing.T) {
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Content-Type", "text/event-stream")
		flusher, _ := w.(http.Flusher)
		fmt.Fprint(w, "id: e1\nevent: insert\ndata: {\"eventType\":\"insert\",\"documentId\":\"d1\",\"document\":{\"count\":\"not-an-int\"}}\n\n")
		flusher.Flush()
		<-r.Context().Done()
	}))
	defer srv.Close()

	type item struct {
		Count int `json:"count"`
	}
	client := testClient(t, srv.URL)
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	var opened atomic.Int32
	reconnect := false
	sub, err := CollectionOf[item](client.DB("app"), "items").Subscribe(ctx, &SubscribeOptions{
		Reconnect: &reconnect,
		OnOpen:    func() { opened.Add(1) },
	})
	if err != nil {
		t.Fatalf("Subscribe: %v", err)
	}
	done := make(chan struct{})
	go func() {
		defer close(done)
		for _, evErr := range sub.Events() {
			if evErr != nil {
				cancel()
				return
			}
		}
	}()
	select {
	case <-sub.Ready():
	case <-time.After(2 * time.Second):
		t.Fatalf("Ready() did not close")
	}
	select {
	case <-done:
	case <-time.After(2 * time.Second):
		cancel()
		<-done
	}
	if opened.Load() != 1 {
		t.Fatalf("expected OnOpen called once, got %d", opened.Load())
	}
	if sub.DeserializationError() == nil {
		t.Fatalf("expected DeserializationError to be recorded")
	}
}

func TestLiveSessionImmediateConnectAndNonRetryableExclusion(t *testing.T) {
	var hits atomic.Int32
	var mu sync.Mutex
	var bodies []map[string]json.RawMessage
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		body, _ := io.ReadAll(r.Body)
		var req struct {
			Queries map[string]json.RawMessage `json:"queries"`
		}
		_ = json.Unmarshal(body, &req)
		mu.Lock()
		bodies = append(bodies, req.Queries)
		mu.Unlock()
		n := hits.Add(1)
		w.Header().Set("Content-Type", "text/event-stream")
		flusher, _ := w.(http.Flusher)
		if n == 1 {
			fmt.Fprint(w, "event: error\ndata: {\"q\":\"bad\",\"code\":\"invalid_query\",\"message\":\"broken\",\"retryable\":false}\n\n")
			flusher.Flush()
			return
		}
		fmt.Fprint(w, "event: live\ndata: {\"w\":{\"e\":1,\"n\":\"n1\",\"s\":1,\"vv\":{\"n1\":1}},\"q\":{\"good\":{\"reset\":true,\"put\":[]}}}\n\n")
		flusher.Flush()
		<-r.Context().Done()
	}))
	defer srv.Close()

	client := testClient(t, srv.URL)
	sess := client.DB("app").Live(&LiveSessionOptions{
		Debounce:       20 * time.Millisecond,
		ReconnectDelay: 5 * time.Millisecond,
	})
	qBad, err := sess.Query("items", &LiveQueryOptions{Name: "bad"})
	if err != nil {
		t.Fatalf("bad Query: %v", err)
	}
	deadline := time.Now().Add(2 * time.Second)
	for time.Now().Before(deadline) && qBad.Status() != LiveStatusError {
		time.Sleep(5 * time.Millisecond)
	}
	if qBad.Status() != LiveStatusError {
		t.Fatalf("expected bad query in error status, got %v", qBad.Status())
	}
	qGood, err := sess.Query("items", &LiveQueryOptions{Name: "good"})
	if err != nil {
		t.Fatalf("good Query: %v", err)
	}
	deadline = time.Now().Add(2 * time.Second)
	for time.Now().Before(deadline) && qGood.Status() != LiveStatusLive {
		time.Sleep(5 * time.Millisecond)
	}
	if qGood.Status() != LiveStatusLive {
		t.Fatalf("expected good query live, got %v", qGood.Status())
	}
	mu.Lock()
	if len(bodies) < 2 {
		mu.Unlock()
		t.Fatalf("expected at least 2 requests, got %d", len(bodies))
	}
	lastBody := bodies[len(bodies)-1]
	mu.Unlock()
	if _, present := lastBody["bad"]; present {
		t.Fatalf("non-retryable query 'bad' should have been excluded from reconnect")
	}
	if _, present := lastBody["good"]; !present {
		t.Fatalf("query 'good' missing on reconnect")
	}
	var cbDone atomic.Bool
	unsub := qGood.Subscribe(func() {
		time.Sleep(25 * time.Millisecond)
		cbDone.Store(true)
	})
	defer unsub()
	qGood.store.SetStatus(LiveStatusReconnecting, nil)
	qGood.store.Refresh()
	waitCtx, waitCancel := context.WithTimeout(context.Background(), 2*time.Second)
	defer waitCancel()
	if err := sess.CloseAndWait(waitCtx); err != nil {
		t.Fatalf("CloseAndWait: %v", err)
	}
	if !cbDone.Load() {
		t.Fatalf("CloseAndWait returned before dispatcher callback finished")
	}
}

func TestLiveSessionFirstQuerySkipsDebounce(t *testing.T) {
	hit := make(chan struct{}, 1)
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		select {
		case hit <- struct{}{}:
		default:
		}
		w.Header().Set("Content-Type", "text/event-stream")
		flusher, _ := w.(http.Flusher)
		fmt.Fprint(w, "event: live\ndata: {\"w\":{\"e\":1,\"n\":\"n1\",\"s\":1,\"vv\":{\"n1\":1}},\"q\":{\"q1\":{\"reset\":true,\"put\":[]}}}\n\n")
		flusher.Flush()
		<-r.Context().Done()
	}))
	defer srv.Close()

	client := testClient(t, srv.URL)
	sess := client.DB("app").Live(&LiveSessionOptions{Debounce: 5 * time.Second})
	defer sess.Close()
	start := time.Now()
	if _, err := sess.Query("items", &LiveQueryOptions{Name: "q1"}); err != nil {
		t.Fatalf("Query: %v", err)
	}
	select {
	case <-hit:
		if elapsed := time.Since(start); elapsed > time.Second {
			t.Fatalf("first query waited for debounce: %v", elapsed)
		}
	case <-time.After(time.Second):
		t.Fatalf("first query did not connect immediately")
	}
}

func TestLiveSessionReconnectFalseNoTransportRetry(t *testing.T) {
	var hits atomic.Int32
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		hits.Add(1)
		w.Header().Set("Content-Type", "application/json")
		w.WriteHeader(http.StatusServiceUnavailable)
		fmt.Fprint(w, `{"code":"service_unavailable","message":"busy"}`)
	}))
	defer srv.Close()

	client := testClient(t, srv.URL)
	maxAtt := 0
	sess := client.DB("app").Live(&LiveSessionOptions{MaxReconnectAttempts: &maxAtt})
	q, err := sess.Query("items", &LiveQueryOptions{Name: "q1"})
	if err != nil {
		t.Fatalf("Query: %v", err)
	}
	deadline := time.Now().Add(2 * time.Second)
	for time.Now().Before(deadline) && q.Status() != LiveStatusError {
		time.Sleep(5 * time.Millisecond)
	}
	if got := hits.Load(); got != 1 {
		t.Fatalf("expected 1 attempt with MaxReconnectAttempts=0, got %d", got)
	}
	ctx, cancel := context.WithTimeout(context.Background(), time.Second)
	defer cancel()
	_ = sess.CloseAndWait(ctx)
}

func TestTypedLiveQueryAndSnapshots(t *testing.T) {
	type task struct {
		Title string `json:"title"`
	}
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Content-Type", "text/event-stream")
		flusher, _ := w.(http.Flusher)
		fmt.Fprint(w, "event: live\ndata: {\"w\":{\"e\":1,\"n\":\"n1\",\"s\":1,\"vv\":{\"n1\":1}},\"q\":{\"q1\":{\"reset\":true,\"total\":1,\"put\":[{\"id\":\"t1\",\"h\":\"h1\",\"createdAt\":\"2026-01-01T00:00:00Z\",\"updatedAt\":\"2026-01-01T00:00:00Z\",\"data\":{\"title\":\"first\"}}]}}}\n\n")
		flusher.Flush()
		time.Sleep(20 * time.Millisecond)
		fmt.Fprint(w, "event: live\ndata: {\"w\":{\"e\":1,\"n\":\"n1\",\"s\":2,\"vv\":{\"n1\":2}},\"q\":{\"q1\":{\"chg\":[[\"t1\",\"h2\",[[\"=\",[\"data\",\"title\"],\"second\"]]]]}}}\n\n")
		flusher.Flush()
		<-r.Context().Done()
	}))
	defer srv.Close()

	client := testClient(t, srv.URL)
	coll := CollectionOf[task](client.DB("app"), "tasks")
	ctx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
	defer cancel()
	verify := false
	tq, err := coll.WatchTyped(ctx, coll.Query().WhereEq("done", false), &LiveSessionOptions{VerifyDigests: &verify})
	if err != nil {
		t.Fatalf("WatchTyped: %v", err)
	}
	defer tq.Close()
	if tq.Live() == nil {
		t.Fatalf("expected non-nil Live()")
	}
	var seen []string
	for snap, err := range tq.Snapshots(ctx) {
		if err != nil {
			t.Fatalf("Snapshots error: %v", err)
		}
		if snap.Ready && len(snap.Items) == 1 {
			seen = append(seen, snap.Items[0].Data.Title)
			if snap.Items[0].Data.Title == "second" {
				break
			}
		}
	}
	if len(seen) == 0 || seen[len(seen)-1] != "second" {
		t.Fatalf("expected typed snapshots ending with 'second', got %v", seen)
	}
	if items := tq.Items(); len(items) != 1 || items[0].Data.Title != "second" {
		t.Fatalf("unexpected Items(): %+v", items)
	}
}

type fakeLiveDB struct {
	mu      sync.Mutex
	created int
}

func (f *fakeLiveDB) Live(opts *LiveSessionOptions) *LiveSession {
	f.mu.Lock()
	f.created++
	f.mu.Unlock()
	return newLiveSession(nil, func(rest ...string) (string, error) {
		return "/databases/app/" + strings.Join(rest, "/"), nil
	}, opts)
}

func TestLiveQueryCacheDedupGraceAndQueryHandles(t *testing.T) {
	db := &fakeLiveDB{}
	cache := NewLiveQueryCache(db, &LiveCacheOptions{Grace: -1})
	defer cache.Close()

	var wg sync.WaitGroup
	subs := make([]*CachedLiveSubscription, 16)
	for i := range subs {
		wg.Add(1)
		go func(idx int) {
			defer wg.Done()
			subs[idx] = cache.AcquireQuery("items", &LiveQueryOptions{
				Sort: []SortSpec{{Field: "name", Direction: Asc}},
			}, "")
		}(i)
	}
	wg.Wait()
	first := subs[0].Handle()
	for i := 1; i < len(subs); i++ {
		if subs[i].Handle() != first {
			t.Fatalf("concurrent AcquireQuery returned different handles at %d", i)
		}
	}
	if handles := cache.QueryHandles("items"); len(handles) != 1 || handles[0] != first {
		t.Fatalf("unexpected QueryHandles(items): %v", handles)
	}
	if handles := cache.QueryHandles("other"); len(handles) != 0 {
		t.Fatalf("expected 0 handles for other, got %d", len(handles))
	}
	if first.Closed() {
		t.Fatalf("Grace=0 closed handle before Retain()")
	}
	release := subs[0].Retain()
	if first.Closed() {
		t.Fatalf("handle closed while retained")
	}
	release()
	if !first.Closed() {
		t.Fatalf("expected handle closed immediately when refcount dropped 1->0 with Grace=0")
	}
}

func TestArrayIndexFieldPatchOps(t *testing.T) {
	raw := []byte(`{"d":"","chg":[["doc1","h2",[["=",["data","tags",1],"go"],["=",["data","tags",2],"fast"],["=",["data","items",0,"name"],"alpha"]]]]}`)
	w, ok := decodeDeltaWire(raw)
	if !ok || !w.Chg.ok || len(w.Chg.v) != 1 {
		t.Fatalf("decodeDeltaWire failed: ok=%v chg=%+v", ok, w.Chg)
	}
	row := &LiveRow{StoredDocument: StoredDocument[Document]{
		ID: "doc1",
		Data: Document{
			"tags":  []any{"a", "b"},
			"items": []any{map[string]any{"name": "old"}},
		},
	}}
	next, ok := applyFieldOps(row, w.Chg.v[0].Ops)
	if !ok {
		t.Fatalf("applyFieldOps failed")
	}
	tags := next.Data["tags"].([]any)
	if len(tags) != 3 || tags[0] != "a" || tags[1] != "go" || tags[2] != "fast" {
		t.Fatalf("unexpected tags: %v", tags)
	}
	items := next.Data["items"].([]any)
	if items[0].(map[string]any)["name"] != "alpha" {
		t.Fatalf("unexpected items: %v", items)
	}
	if orig := row.Data["tags"].([]any); len(orig) != 2 || orig[1] != "b" {
		t.Fatalf("original row mutated: %v", orig)
	}
	removed, ok := applyFieldOps(next, []liveWireFieldOp{{Op: liveFieldUnset, Path: []string{"data", "tags", "1"}}})
	if !ok {
		t.Fatalf("unset array element failed")
	}
	rtags := removed.Data["tags"].([]any)
	if len(rtags) != 2 || rtags[0] != "a" || rtags[1] != "fast" {
		t.Fatalf("unexpected tags after unset: %v", rtags)
	}
	if _, ok := fieldOpFromAny([]any{"=", []any{"data", -1}, "x"}); ok {
		t.Fatalf("negative index should be rejected")
	}
	if _, ok := fieldOpFromAny([]any{"=", []any{"data", 1.5}, "x"}); ok {
		t.Fatalf("fractional index should be rejected")
	}
	var fallback liveWireFieldOp
	if err := json.Unmarshal([]byte(`["=",["data","tags",0],"x"]`), &fallback); err != nil {
		t.Fatalf("Unmarshal fallback failed: %v", err)
	}
}

func TestLiveCacheKeyCanonicalizationAndValidation(t *testing.T) {
	k1 := liveCacheKey("query", "items", &LiveQueryOptions{
		Sort:    []SortSpec{{Field: "a"}},
		Select:  []string{},
		Include: []IncludeSpec{},
	})
	k2 := liveCacheKey("query", "items", &LiveQueryOptions{
		Sort: []SortSpec{{Field: "a", Direction: Asc}},
	})
	k3 := liveCacheKey("query", "items", &LiveQueryOptions{
		Sort: []SortSpec{{Field: "a", Direction: SortDirection("asc")}},
	})
	if k1 != k2 || k2 != k3 {
		t.Fatalf("sort/empty-slice keys differ:\n  k1=%s\n  k2=%s\n  k3=%s", k1, k2, k3)
	}
	a1 := liveCacheKey("aggregate", "items", &LiveAggregateOptions{
		GroupBy: []string{},
		Metrics: []AggregateMetric{{As: "c", Function: AggCount}},
	})
	a2 := liveCacheKey("aggregate", "items", &LiveAggregateOptions{
		Metrics: []AggregateMetric{{As: "c", Function: AggregateFunction("count")}},
	})
	if a1 != a2 {
		t.Fatalf("aggregate keys differ:\n  a1=%s\n  a2=%s", a1, a2)
	}
	if _, err := liveRequestInput("items", &QueryRequest{Sort: []SortSpec{{Expr: &Expr{}}}}); err == nil {
		t.Fatalf("expected Sort.Expr rejection")
	}
	if _, err := liveAggregateRequest(&LiveAggregateOptions{Groups: []AggregateGroup{{}}}); err == nil {
		t.Fatalf("expected Groups rejection")
	}
	client := testClient(t, "http://127.0.0.1:1")
	dbA := client.DB("a")
	dbB := client.DB("b")
	sessA := dbA.Live(nil)
	defer sessA.Close()
	if _, err := WatchOnSession(sessA, dbB.Collection("items").Query(), nil); err == nil {
		t.Fatalf("expected cross-database WatchOnSession error")
	}
	cacheA := NewLiveQueryCache(dbA, nil)
	defer cacheA.Close()
	badSub := AcquireWatch(cacheA, dbB.Collection("items").Query(), "")
	if badSub.Handle().Err() == nil {
		t.Fatalf("expected cross-database AcquireWatch error")
	}
}
