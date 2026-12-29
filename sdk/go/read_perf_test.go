package terrascale

import (
	"bytes"
	"context"
	"encoding/base64"
	"encoding/json"
	"fmt"
	"math"
	"net/http"
	"slices"
	"sync"
	"sync/atomic"
	"testing"
	"time"
)

func TestReadDiagnosticsSnapshotsResetAndCFStatuses(t *testing.T) {
	var mu sync.Mutex
	var events []ReadDiagnosticEvent
	diag := newReadDiagnostics(ReadDiagnosticsOptions{
		CostPerMillionRequestsCents: 100,
		OnEvent: func(ev ReadDiagnosticEvent) {
			mu.Lock()
			events = append(events, ev)
			mu.Unlock()
		},
	})

	diag.recordLogicalRead(10)
	diag.recordReadRequestSent()
	diag.recordReadRequestSent()
	diag.recordBatch("orders", 5, 4, 1)
	diag.recordCoalesced("in_flight", "/databases/app/collections/orders/documents/1", 2)
	diag.recordCacheHit("/databases/app/collections/orders/documents/2", false, 512)
	diag.recordCacheHit("/databases/app/collections/orders/documents/3", true, 256)
	diag.recordCacheRevalidation("/databases/app/collections/orders/documents/4", true, 128)
	diag.recordCacheRevalidation("/databases/app/collections/orders/documents/5", false, 999)
	diag.recordCacheMiss("/databases/app/collections/orders/documents/6")
	diag.recordCacheWrite("/databases/app/collections/orders/documents/6", 64)
	diag.recordCacheInvalidation("doc_write", 2)
	diag.recordCacheAuthPurge("logout", 3)

	for _, hdr := range []string{"HIT", "miss", "EXPIRED", "stale", "REVALIDATED", "DYNAMIC", "BYPASS", "UPDATING", "  ", ""} {
		diag.recordCFStatus(hdr)
	}

	snap := diag.snapshot()
	if snap.LogicalReads != 10 {
		t.Fatalf("LogicalReads = %d, want 10", snap.LogicalReads)
	}
	if snap.ReadRequestsSent != 2 {
		t.Fatalf("ReadRequestsSent = %d, want 2", snap.ReadRequestsSent)
	}
	if snap.BatchedReadCalls != 4 || snap.BatchExecutions != 1 {
		t.Fatalf("batch counts = (%d, %d), want (4, 1)", snap.BatchedReadCalls, snap.BatchExecutions)
	}
	if snap.RequestsAvoidedByBatching != 3 {
		t.Fatalf("RequestsAvoidedByBatching = %d, want 3", snap.RequestsAvoidedByBatching)
	}
	if snap.RequestsAvoidedByCoalescing != 3 {
		t.Fatalf("RequestsAvoidedByCoalescing = %d, want 3", snap.RequestsAvoidedByCoalescing)
	}
	if snap.CacheHits != 2 || snap.CacheStaleHits != 1 {
		t.Fatalf("cache hits = (%d, %d), want (2, 1)", snap.CacheHits, snap.CacheStaleHits)
	}
	if snap.CacheRevalidations != 2 || snap.CacheNotModified != 1 {
		t.Fatalf("revalidations = (%d, %d), want (2, 1)", snap.CacheRevalidations, snap.CacheNotModified)
	}
	if snap.CacheMisses != 1 || snap.CacheWrites != 1 || snap.CacheInvalidations != 1 || snap.CacheAuthPurges != 1 {
		t.Fatalf("unexpected cache counts: %+v", snap)
	}
	if snap.CFCacheHit != 1 || snap.CFCacheMiss != 1 || snap.CFCacheExpired != 1 || snap.CFCacheStale != 1 ||
		snap.CFCacheRevalidated != 1 || snap.CFCacheDynamic != 1 || snap.CFCacheBypass != 1 ||
		snap.CFCacheOther != 1 || snap.CFCacheUnavailable != 2 {
		t.Fatalf("unexpected CF counts: %+v", snap)
	}
	if snap.TotalRequestsAvoidedLocally != 8 {
		t.Fatalf("TotalRequestsAvoidedLocally = %d, want 8", snap.TotalRequestsAvoidedLocally)
	}
	if snap.ConfirmedOriginRequestsAvoided != 9 {
		t.Fatalf("ConfirmedOriginRequestsAvoided = %d, want 9", snap.ConfirmedOriginRequestsAvoided)
	}
	if snap.OriginRequestsEstimatedSent != 1 {
		t.Fatalf("OriginRequestsEstimatedSent = %d, want 1", snap.OriginRequestsEstimatedSent)
	}
	if snap.ResponseBytesAvoided != 896 {
		t.Fatalf("ResponseBytesAvoided = %d, want 896", snap.ResponseBytesAvoided)
	}
	if math.Abs(snap.EstimatedCostSavedCents-0.0009) > 1e-9 {
		t.Fatalf("EstimatedCostSavedCents = %v, want 0.0009", snap.EstimatedCostSavedCents)
	}
	if math.Abs(snap.OriginRequestReductionRatio-0.9) > 1e-9 {
		t.Fatalf("OriginRequestReductionRatio = %v, want 0.9", snap.OriginRequestReductionRatio)
	}

	mu.Lock()
	eventCount := len(events)
	mu.Unlock()
	if eventCount == 0 {
		t.Fatal("expected diagnostic events to be emitted")
	}

	diag.reset()
	afterReset := diag.snapshot()
	if afterReset.LogicalReads != 0 || afterReset.ReadRequestsSent != 0 || afterReset.CacheHits != 0 ||
		afterReset.CFCacheHit != 0 || afterReset.ResponseBytesAvoided != 0 || afterReset.EstimatedCostSavedCents != 0 {
		t.Fatalf("expected all counters reset, got %+v", afterReset)
	}
}

func TestReadDiagnosticsPanicSafeCallback(t *testing.T) {
	diag := newReadDiagnostics(ReadDiagnosticsOptions{
		OnEvent: func(ReadDiagnosticEvent) {
			panic("boom")
		},
	})
	diag.recordCacheHit("/test", false, 128)
	diag.recordCFStatus("HIT")
	snap := diag.snapshot()
	if snap.CacheHits != 1 || snap.CFCacheHit != 1 {
		t.Fatalf("expected counters recorded despite panicking callback, got %+v", snap)
	}
}

func TestInFlightReadsCoalescingAndClone(t *testing.T) {
	diag := newReadDiagnostics(ReadDiagnosticsOptions{})
	inf := newInFlightReads(diag)
	var calls atomic.Int32
	started := make(chan struct{})
	release := make(chan struct{})

	const n = 5
	results := make([][]byte, n)
	errs := make([]error, n)
	var wg sync.WaitGroup
	wg.Add(n)
	for i := 0; i < n; i++ {
		idx := i
		go func() {
			defer wg.Done()
			res, err := inf.do(context.Background(), "key-1", func(_ context.Context) ([]byte, error) {
				if calls.Add(1) == 1 {
					close(started)
				}
				<-release
				return []byte(`{"v":1}`), nil
			})
			results[idx] = res
			errs[idx] = err
		}()
	}

	<-started
	time.Sleep(15 * time.Millisecond)
	close(release)
	wg.Wait()

	if got := calls.Load(); got != 1 {
		t.Fatalf("underlying calls = %d, want 1", got)
	}
	for i := 0; i < n; i++ {
		if errs[i] != nil {
			t.Fatalf("caller %d err = %v", i, errs[i])
		}
		if string(results[i]) != `{"v":1}` {
			t.Fatalf("caller %d body = %q", i, string(results[i]))
		}
	}
	results[0][0] = 'X'
	if results[1][0] == 'X' {
		t.Fatal("expected independent byte clones per caller")
	}
	if snap := diag.snapshot(); snap.RequestsAvoidedByCoalescing != n-1 {
		t.Fatalf("RequestsAvoidedByCoalescing = %d, want %d", snap.RequestsAvoidedByCoalescing, n-1)
	}
}

func TestInFlightReadsWaiterCancellation(t *testing.T) {
	inf := newInFlightReads(nil)
	started := make(chan struct{})
	release := make(chan struct{})
	var ctxCancelled atomic.Bool

	ctx1, cancel1 := context.WithCancel(context.Background())
	ctx2, cancel2 := context.WithCancel(context.Background())
	defer cancel2()

	err1Ch := make(chan error, 1)
	res2Ch := make(chan []byte, 1)
	err2Ch := make(chan error, 1)

	go func() {
		_, err := inf.do(ctx1, "shared", func(ctx context.Context) ([]byte, error) {
			close(started)
			<-release
			if ctx.Err() != nil {
				ctxCancelled.Store(true)
				return nil, ctx.Err()
			}
			return []byte("ok"), nil
		})
		err1Ch <- err
	}()
	<-started

	go func() {
		res, err := inf.do(ctx2, "shared", func(_ context.Context) ([]byte, error) {
			return []byte("unexpected"), nil
		})
		res2Ch <- res
		err2Ch <- err
	}()
	time.Sleep(15 * time.Millisecond)

	cancel1()
	if err := <-err1Ch; err == nil {
		t.Fatal("expected caller 1 cancellation error")
	}
	close(release)

	if err := <-err2Ch; err != nil {
		t.Fatalf("caller 2 unexpected err = %v", err)
	}
	if got := string(<-res2Ch); got != "ok" {
		t.Fatalf("caller 2 got %q, want ok", got)
	}
	if ctxCancelled.Load() {
		t.Fatal("underlying context must not cancel when one waiter remains")
	}

	allStarted := make(chan struct{})
	allCancelled := make(chan struct{})
	cA, cancelA := context.WithCancel(context.Background())
	cB, cancelB := context.WithCancel(context.Background())
	var wg sync.WaitGroup
	wg.Add(2)
	go func() {
		defer wg.Done()
		_, _ = inf.do(cA, "cancel-all", func(ctx context.Context) ([]byte, error) {
			close(allStarted)
			<-ctx.Done()
			close(allCancelled)
			return nil, ctx.Err()
		})
	}()
	<-allStarted
	go func() {
		defer wg.Done()
		_, _ = inf.do(cB, "cancel-all", func(ctx context.Context) ([]byte, error) {
			return []byte("never"), nil
		})
	}()
	time.Sleep(15 * time.Millisecond)
	cancelA()
	cancelB()
	select {
	case <-allCancelled:
	case <-time.After(time.Second):
		t.Fatal("expected underlying fetch context cancellation when all waiters cancel")
	}
	wg.Wait()
}

func TestInFlightReadsInvalidateAndPanicRecovery(t *testing.T) {
	inf := newInFlightReads(nil)
	var calls atomic.Int32
	firstStarted := make(chan struct{})
	firstGate := make(chan struct{})

	resCh := make(chan []byte, 1)
	errCh := make(chan error, 1)
	go func() {
		res, err := inf.do(context.Background(), "doc-1", func(_ context.Context) ([]byte, error) {
			n := calls.Add(1)
			if n == 1 {
				close(firstStarted)
				<-firstGate
				return []byte("stale-pre-write"), nil
			}
			return []byte("fresh-post-write"), nil
		})
		resCh <- res
		errCh <- err
	}()

	<-firstStarted
	before := inf.currentEpoch()
	inf.invalidate()
	if inf.currentEpoch() != before+1 {
		t.Fatal("expected epoch bump on invalidate")
	}
	close(firstGate)

	if err := <-errCh; err != nil {
		t.Fatalf("unexpected err = %v", err)
	}
	if got := string(<-resCh); got != "fresh-post-write" {
		t.Fatalf("got %q, want fresh-post-write", got)
	}

	_, err := inf.do(context.Background(), "panic-key", func(_ context.Context) ([]byte, error) {
		panic("kaboom")
	})
	sdkErr, ok := AsSdkError(err)
	if !ok || sdkErr.Code != CodeCallbackPanicked {
		t.Fatalf("expected CodeCallbackPanicked, got %v", err)
	}
}

func TestReadBatcherCoalescingWindowAndFlush(t *testing.T) {
	diag := newReadDiagnostics(ReadDiagnosticsOptions{})
	batcher := newReadBatcher(&ReadBatchingOptions{
		Window:       80 * time.Millisecond,
		MaxBatchSize: 100,
		URLLimit:     2048,
	}, diag)

	var mu sync.Mutex
	var fetchCalls [][]string
	fetch := func(_ context.Context, ids []string) (map[string]json.RawMessage, error) {
		mu.Lock()
		fetchCalls = append(fetchCalls, slices.Clone(ids))
		mu.Unlock()
		out := make(map[string]json.RawMessage, len(ids))
		for _, id := range ids {
			if id == "missing" {
				continue
			}
			out[id] = json.RawMessage(fmt.Sprintf(`{"id":%q}`, id))
		}
		return out, nil
	}

	key := readBatchKey{collection: "items", includeKey: "author", selectKey: "id,name", bookmark: "bm1"}
	ids := []string{"b", "a", "a", "c", "missing"}
	results := make([]json.RawMessage, len(ids))
	errs := make([]error, len(ids))
	var wg sync.WaitGroup
	wg.Add(len(ids))
	for i, id := range ids {
		idx, docID := i, id
		go func() {
			defer wg.Done()
			results[idx], errs[idx] = batcher.get(context.Background(), key, docID, fetch)
		}()
	}

	time.Sleep(15 * time.Millisecond)
	batcher.flush()
	wg.Wait()

	mu.Lock()
	defer mu.Unlock()
	if len(fetchCalls) != 1 {
		t.Fatalf("fetch calls = %d, want 1 (%v)", len(fetchCalls), fetchCalls)
	}
	wantSorted := []string{"a", "b", "c", "missing"}
	if !slices.Equal(fetchCalls[0], wantSorted) {
		t.Fatalf("batch ids = %v, want %v", fetchCalls[0], wantSorted)
	}
	for i, id := range ids {
		if id == "missing" {
			if !IsNotFound(errs[i]) {
				t.Fatalf("expected 404 for missing id, got %v", errs[i])
			}
			continue
		}
		if errs[i] != nil {
			t.Fatalf("id %s err = %v", id, errs[i])
		}
		want := fmt.Sprintf(`{"id":%q}`, id)
		if string(results[i]) != want {
			t.Fatalf("id %s got %s, want %s", id, string(results[i]), want)
		}
	}
	results[1][0] = 'Z'
	if results[2][0] == 'Z' {
		t.Fatal("expected independent cloned raw JSON per caller")
	}

	snap := diag.snapshot()
	if snap.LogicalReads != 5 || snap.BatchedReadCalls != 4 || snap.BatchExecutions != 1 {
		t.Fatalf("unexpected batch diag snapshot: %+v", snap)
	}
	if snap.RequestsAvoidedByBatching != 3 || snap.RequestsAvoidedByCoalescing != 1 {
		t.Fatalf("unexpected avoidance counts: batch=%d coalesce=%d", snap.RequestsAvoidedByBatching, snap.RequestsAvoidedByCoalescing)
	}
}

func TestReadBatcherChunkingLimits(t *testing.T) {
	b := newReadBatcher(&ReadBatchingOptions{MaxBatchSize: 9999, URLLimit: 180}, nil)
	if b.maxBatchSize != maxReadBatchSize {
		t.Fatalf("maxBatchSize = %d, want cap %d", b.maxBatchSize, maxReadBatchSize)
	}

	ids := make([]string, 0, 20)
	for i := 0; i < 20; i++ {
		ids = append(ids, fmt.Sprintf("document-id-%03d", i))
	}
	chunks := chunkIDsForBatch(ids, "", "", 10, 180)
	if len(chunks) <= 2 {
		t.Fatalf("expected URL-limited binary search chunking to split into >2 chunks, got %d", len(chunks))
	}
	var seen []string
	for _, chunk := range chunks {
		if len(chunk) > 10 {
			t.Fatalf("chunk size %d exceeds maxBatchSize", len(chunk))
		}
		if len(chunk) > 1 && !fitsBatchChunk(chunk, "", "", 180) {
			t.Fatalf("chunk %v exceeds url limit 180", chunk)
		}
		seen = append(seen, chunk...)
	}
	if !slices.Equal(seen, ids) {
		t.Fatalf("chunked ids mismatch: got %v, want %v", seen, ids)
	}

	disabled := false
	if newReadBatcher(&ReadBatchingOptions{Enabled: &disabled}, nil) != nil {
		t.Fatal("expected nil batcher when Enabled=false")
	}
}

func TestReadBatcherSharedCancellation(t *testing.T) {
	batcher := newReadBatcher(&ReadBatchingOptions{Window: 20 * time.Millisecond}, nil)
	key := readBatchKey{collection: "docs"}

	started := make(chan struct{})
	release := make(chan struct{})
	var fetchCtxCancelled atomic.Bool
	fetch := func(ctx context.Context, ids []string) (map[string]json.RawMessage, error) {
		close(started)
		<-release
		if ctx.Err() != nil {
			fetchCtxCancelled.Store(true)
			return nil, ctx.Err()
		}
		out := make(map[string]json.RawMessage, len(ids))
		for _, id := range ids {
			out[id] = json.RawMessage(`{"ok":true}`)
		}
		return out, nil
	}

	ctx1, cancel1 := context.WithCancel(context.Background())
	err1Ch := make(chan error, 1)
	res2Ch := make(chan json.RawMessage, 1)
	err2Ch := make(chan error, 1)

	go func() {
		_, err := batcher.get(ctx1, key, "1", fetch)
		err1Ch <- err
	}()
	go func() {
		raw, err := batcher.get(context.Background(), key, "2", fetch)
		res2Ch <- raw
		err2Ch <- err
	}()
	<-started
	cancel1()
	if err := <-err1Ch; err == nil {
		t.Fatal("expected caller 1 cancel error")
	}
	close(release)
	if err := <-err2Ch; err != nil {
		t.Fatalf("caller 2 unexpected err = %v", err)
	}
	if string(<-res2Ch) != `{"ok":true}` {
		t.Fatal("unexpected caller 2 payload")
	}
	if fetchCtxCancelled.Load() {
		t.Fatal("batch fetch context must stay alive while caller 2 waits")
	}

	allStarted := make(chan struct{})
	allCancelled := make(chan struct{})
	cA, cancelA := context.WithCancel(context.Background())
	cB, cancelB := context.WithCancel(context.Background())
	fetchCancel := func(ctx context.Context, ids []string) (map[string]json.RawMessage, error) {
		close(allStarted)
		<-ctx.Done()
		close(allCancelled)
		return nil, ctx.Err()
	}
	var wg sync.WaitGroup
	wg.Add(2)
	go func() {
		defer wg.Done()
		_, _ = batcher.get(cA, readBatchKey{collection: "docs2"}, "a", fetchCancel)
	}()
	go func() {
		defer wg.Done()
		_, _ = batcher.get(cB, readBatchKey{collection: "docs2"}, "b", fetchCancel)
	}()
	<-allStarted
	cancelA()
	cancelB()
	select {
	case <-allCancelled:
	case <-time.After(time.Second):
		t.Fatal("expected batch fetch context cancellation when all callers cancel")
	}
	wg.Wait()
}

func TestMemoryReadCacheLRU(t *testing.T) {
	ctx := context.Background()
	mem := NewMemoryReadCache(2)

	if err := mem.Set(ctx, "a", &ReadCacheEntry{Key: "a", Body: []byte("1")}); err != nil {
		t.Fatal(err)
	}
	if err := mem.Set(ctx, "b", &ReadCacheEntry{Key: "b", Body: []byte("2")}); err != nil {
		t.Fatal(err)
	}
	gotA, err := mem.Get(ctx, "a")
	if err != nil || gotA == nil || string(gotA.Body) != "1" {
		t.Fatalf("get a = %+v, err=%v", gotA, err)
	}
	gotA.Body[0] = 'X'
	gotA2, _ := mem.Get(ctx, "a")
	if gotA2.Body[0] != '1' {
		t.Fatal("expected cloned body in MemoryReadCache")
	}

	_ = mem.Set(ctx, "c", &ReadCacheEntry{Key: "c", Body: []byte("3")})
	if gotB, _ := mem.Get(ctx, "b"); gotB != nil {
		t.Fatal("expected LRU entry b to be evicted")
	}
	keys, _ := mem.Keys(ctx)
	if !slices.Equal(keys, []string{"c", "a"}) {
		t.Fatalf("keys = %v, want [c a]", keys)
	}

	_ = mem.Delete(ctx, "a")
	if got, _ := mem.Get(ctx, "a"); got != nil {
		t.Fatal("expected a deleted")
	}
	_ = mem.Clear(ctx)
	keys, _ = mem.Keys(ctx)
	if len(keys) != 0 {
		t.Fatalf("expected empty keys after clear, got %v", keys)
	}
}

func TestReadCacheDirectivesETag304AndSWR(t *testing.T) {
	diag := newReadDiagnostics(ReadDiagnosticsOptions{})
	cache := newReadCache(&ReadCacheOptions{
		Enabled:       true,
		MaxEntries:    100,
		MaxEntryBytes: 1024,
		DefaultTTL:    10 * time.Second,
	}, diag)

	ctx := context.Background()
	scope := cache.deriveScopeHash("https://api.example.com", "token", "tok-1", http.Header{"X-Tenant": []string{"t1"}})
	scope2 := cache.deriveScopeHash("https://api.example.com", "token", "tok-2", http.Header{"X-Tenant": []string{"t1"}})
	if scope == "" || scope == scope2 {
		t.Fatalf("expected distinct non-empty scope hashes: %q vs %q", scope, scope2)
	}

	route := "/projects/p1/databases/app/collections/users/documents/u1"
	now := time.Now()
	hdrs := http.Header{}
	hdrs.Set("Cache-Control", "max-age=60, s-maxage=30, stale-while-revalidate=20")
	hdrs.Set("ETag", `"v1"`)
	hdrs.Set("Cache-Tag", "col:p1:app:users, doc:p1:app:users:u1")

	if !cache.store(ctx, scope, route, []byte(`{"name":"alice"}`), hdrs, time.Time{}, cache.currentWriteGen(), cache.currentAuthEpoch(), now) {
		t.Fatal("expected store success")
	}

	if res := cache.lookup(ctx, scope, route, ReadCacheDefault, now.Add(10*time.Second)); res.state != cacheStateHit || res.stale {
		t.Fatalf("expected fresh hit, got %+v", res)
	}
	if res := cache.lookup(ctx, scope, route, ReadCacheNoCache, now.Add(10*time.Second)); res.state != cacheStateRevalidate {
		t.Fatalf("expected revalidate for no-cache mode, got %+v", res)
	}
	if res := cache.lookup(ctx, scope, route, ReadCacheReload, now.Add(10*time.Second)); res.state != cacheStateMiss {
		t.Fatalf("expected miss for reload mode, got %+v", res)
	}
	if res := cache.lookup(ctx, scope, route, ReadCacheNoStore, now.Add(10*time.Second)); res.state != cacheStateMiss {
		t.Fatalf("expected miss for no-store mode, got %+v", res)
	}

	staleRes := cache.lookup(ctx, scope, route, ReadCacheDefault, now.Add(35*time.Second))
	if staleRes.state != cacheStateHit || !staleRes.stale {
		t.Fatalf("expected stale hit within SWR window, got %+v", staleRes)
	}
	revalRes := cache.lookup(ctx, scope, route, ReadCacheDefault, now.Add(55*time.Second))
	if revalRes.state != cacheStateRevalidate || revalRes.entry.ETag != `"v1"` {
		t.Fatalf("expected revalidate after SWR window, got %+v", revalRes)
	}

	notModHdrs := http.Header{}
	notModHdrs.Set("Cache-Control", "max-age=60")
	if !cache.refreshOnNotModified(ctx, scope, route, revalRes.entry, notModHdrs, time.Time{}, cache.currentWriteGen(), cache.currentAuthEpoch(), now.Add(55*time.Second)) {
		t.Fatal("expected 304 refresh success")
	}
	if res := cache.lookup(ctx, scope, route, ReadCacheDefault, now.Add(70*time.Second)); res.state != cacheStateHit || res.stale {
		t.Fatalf("expected fresh hit after 304 refresh, got %+v", res)
	}

	noStoreHdrs := http.Header{}
	noStoreHdrs.Set("Cache-Control", "no-store")
	if cache.store(ctx, scope, "/projects/p1/databases/app/collections/users/documents/u2", []byte("{}"), noStoreHdrs, time.Time{}, cache.currentWriteGen(), cache.currentAuthEpoch(), now) {
		t.Fatal("expected no-store response rejected")
	}
	if cache.store(ctx, scope, "/projects/p1/databases/app/collections/users/documents/u3", bytes.Repeat([]byte("x"), 2048), hdrs, time.Time{}, cache.currentWriteGen(), cache.currentAuthEpoch(), now) {
		t.Fatal("expected oversized response rejected")
	}

	mustRevalHdrs := http.Header{}
	mustRevalHdrs.Set("Cache-Control", "max-age=10, stale-while-revalidate=60, must-revalidate")
	routeMR := "/projects/p1/databases/app/collections/users/documents/mr"
	if !cache.store(ctx, scope, routeMR, []byte("{}"), mustRevalHdrs, time.Time{}, cache.currentWriteGen(), cache.currentAuthEpoch(), now) {
		t.Fatal("expected must-revalidate store success")
	}
	if res := cache.lookup(ctx, scope, routeMR, ReadCacheDefault, now.Add(15*time.Second)); res.state != cacheStateMiss {
		t.Fatalf("expected must-revalidate to disallow stale serving, got %+v", res)
	}

	swrGate := make(chan struct{})
	swrStarted := make(chan struct{})
	swrRoute := "/projects/p1/databases/app/collections/users/documents/swr"
	swrHdrs := http.Header{}
	swrHdrs.Set("Cache-Control", "max-age=1, stale-while-revalidate=30")
	swrHdrs.Set("ETag", `"old"`)
	cache.store(ctx, scope, swrRoute, []byte(`{"v":"old"}`), swrHdrs, time.Time{}, cache.currentWriteGen(), cache.currentAuthEpoch(), now)
	entry := cache.lookup(ctx, scope, swrRoute, ReadCacheDefault, now.Add(2*time.Second)).entry
	started := cache.revalidateInBackground(scope, swrRoute, entry, time.Time{}, func(_ context.Context, ifNoneMatch string) ([]byte, int, http.Header, error) {
		if ifNoneMatch != `"old"` {
			t.Errorf("ifNoneMatch = %q, want %q", ifNoneMatch, `"old"`)
		}
		close(swrStarted)
		<-swrGate
		h := http.Header{}
		h.Set("Cache-Control", "max-age=60")
		h.Set("ETag", `"stale-write"`)
		return []byte(`{"v":"should-not-overwrite"}`), http.StatusOK, h, nil
	})
	if !started {
		t.Fatal("expected background revalidation started")
	}
	<-swrStarted
	if cache.revalidateInBackground(scope, swrRoute, entry, time.Time{}, func(_ context.Context, _ string) ([]byte, int, http.Header, error) {
		return nil, http.StatusOK, nil, nil
	}) {
		t.Fatal("expected duplicate background revalidation suppressed")
	}
	cache.invalidateMutation(ctx, scope, http.MethodPut, swrRoute, nil)
	close(swrGate)
	cache.waitRevalidations()

	if res := cache.lookup(ctx, scope, swrRoute, ReadCacheDefault, now.Add(3*time.Second)); res.state != cacheStateMiss {
		t.Fatalf("expected invalidated entry NOT overwritten by stale SWR revalidation, got %+v", res)
	}
}

func TestReadCacheInvalidationAuthPurgeAndTokenExpiry(t *testing.T) {
	diag := newReadDiagnostics(ReadDiagnosticsOptions{})
	cache := newReadCache(&ReadCacheOptions{Enabled: true}, diag)
	ctx := context.Background()
	now := time.Now()
	scope := cache.deriveScopeHash("https://api.example.com", "apikey", "ts_test", nil)

	hdrs := http.Header{}
	hdrs.Set("Cache-Control", "max-age=60")
	rUser1 := "/projects/p1/databases/app/collections/users/documents/u1"
	rUser2 := "/projects/p1/databases/app/collections/users/documents/u2"
	rList := "/projects/p1/databases/app/collections/users/documents?limit=10"
	rOther := "/projects/p1/databases/app/collections/orders/documents/o1"
	rTag := "/projects/p1/databases/app/collections/orders/documents/o2?include=user"

	cache.store(ctx, scope, rUser1, []byte("{}"), hdrs, time.Time{}, cache.currentWriteGen(), cache.currentAuthEpoch(), now)
	cache.store(ctx, scope, rUser2, []byte("{}"), hdrs, time.Time{}, cache.currentWriteGen(), cache.currentAuthEpoch(), now)
	cache.store(ctx, scope, rList, []byte("{}"), hdrs, time.Time{}, cache.currentWriteGen(), cache.currentAuthEpoch(), now)
	cache.store(ctx, scope, rOther, []byte("{}"), hdrs, time.Time{}, cache.currentWriteGen(), cache.currentAuthEpoch(), now)
	tagHdrs := http.Header{}
	tagHdrs.Set("Cache-Control", "max-age=60")
	tagHdrs.Set("Cache-Tag", "doc:p1:app:users:u1")
	cache.store(ctx, scope, rTag, []byte("{}"), tagHdrs, time.Time{}, cache.currentWriteGen(), cache.currentAuthEpoch(), now)

	removed := cache.invalidateMutation(ctx, scope, http.MethodPatch, rUser1, nil)
	if removed != 3 {
		t.Fatalf("removed = %d, want 3 (u1, list, tagged o2)", removed)
	}
	if cache.lookup(ctx, scope, rUser2, ReadCacheDefault, now).state != cacheStateHit {
		t.Fatal("expected unrelated u2 preserved")
	}
	if cache.lookup(ctx, scope, rOther, ReadCacheDefault, now).state != cacheStateHit {
		t.Fatal("expected unrelated orders/o1 preserved")
	}

	purged := cache.purgeScope(ctx, scope, "logout")
	if purged != 2 {
		t.Fatalf("purged = %d, want 2", purged)
	}
	if cache.lookup(ctx, scope, rUser2, ReadCacheDefault, now).state != cacheStateMiss {
		t.Fatal("expected u2 purged")
	}

	shortExp := now.Add(5 * time.Second)
	cache.store(ctx, scope, rUser1, []byte("{}"), hdrs, shortExp, cache.currentWriteGen(), cache.currentAuthEpoch(), now)
	if cache.lookup(ctx, scope, rUser1, ReadCacheDefault, now.Add(6*time.Second)).state != cacheStateMiss {
		t.Fatal("expected entry TTL clamped by token expiry")
	}

	futureExp := now.Add(2 * time.Minute).Unix()
	payload := base64.RawURLEncoding.EncodeToString([]byte(fmt.Sprintf(`{"exp":%d}`, futureExp)))
	jwt := "hdr." + payload + ".sig"
	expired, expTime, ok := inspectTokenExpiry(jwt, now)
	if !ok || expired || expTime.Unix() != futureExp {
		t.Fatalf("unexpected jwt expiry inspection: expired=%v exp=%v ok=%v", expired, expTime, ok)
	}
	if !isReadOnlyPostPath("/projects/p1/databases/app/collections/users/query") {
		t.Fatal("expected query POST path classified as read-only")
	}
	if isReadOnlyPostPath("/projects/p1/databases/app/collections/users/documents") {
		t.Fatal("expected documents POST path NOT classified as read-only")
	}

	if err := cache.clear(ctx); err != nil {
		t.Fatal(err)
	}
	if snap := diag.snapshot(); snap.CacheInvalidations != 1 || snap.CacheAuthPurges != 1 {
		t.Fatalf("unexpected diag counts: %+v", snap)
	}
}
