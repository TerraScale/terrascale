package terrascale

import (
	"context"
	"encoding/json"
	"errors"
	"io"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"
)

func TestWave2ReadBatchingCoalescesGets(t *testing.T) {
	var batchRequests atomic.Int32
	var singleRequests atomic.Int32

	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Content-Type", "application/json")
		if r.Method == http.MethodGet && r.URL.Path == "/databases/app/collections/orders/documents" {
			batchRequests.Add(1)
			where := r.URL.Query().Get("where")
			if !strings.Contains(where, `"op":"In"`) {
				t.Errorf("expected In filter in batch query, got %s", where)
			}
			_, _ = w.Write([]byte(`{"items":[{"id":"d1","createdAt":"2026-01-01T00:00:00.000Z","updatedAt":"2026-01-01T00:00:00.000Z","data":{"name":"one"}},{"id":"d2","createdAt":"2026-01-01T00:00:00.000Z","updatedAt":"2026-01-01T00:00:00.000Z","data":{"name":"two"}}]}`))
			return
		}
		if r.Method == http.MethodGet && strings.HasPrefix(r.URL.Path, "/databases/app/collections/orders/documents/") {
			singleRequests.Add(1)
			w.WriteHeader(http.StatusNotFound)
			_, _ = w.Write([]byte(`{"error":"not found","code":"document_not_found"}`))
			return
		}
		w.WriteHeader(http.StatusNotFound)
	}))
	defer srv.Close()

	client, err := NewClient(ClientOptions{
		URL:    srv.URL,
		APIKey: "test-key",
		ReadBatching: &ReadBatchingOptions{
			Window: 25 * time.Millisecond,
		},
	})
	if err != nil {
		t.Fatalf("NewClient failed: %v", err)
	}

	col := client.DB("app").Collection("orders")
	ids := []string{"d1", "d2", "d1", "missing"}
	results := make([]*StoredDocument[Document], len(ids))
	errs := make([]error, len(ids))

	var wg sync.WaitGroup
	wg.Add(len(ids))
	for i, id := range ids {
		go func(idx int, docID string) {
			defer wg.Done()
			results[idx], errs[idx] = col.Get(context.Background(), docID, nil)
		}(i, id)
	}
	wg.Wait()

	if batchRequests.Load() != 1 {
		t.Fatalf("batchRequests = %d, want 1", batchRequests.Load())
	}
	if singleRequests.Load() != 0 {
		t.Fatalf("singleRequests = %d, want 0", singleRequests.Load())
	}
	if errs[0] != nil || results[0].Data["name"] != "one" {
		t.Fatalf("d1 result = (%v, %v)", results[0], errs[0])
	}
	if errs[1] != nil || results[1].Data["name"] != "two" {
		t.Fatalf("d2 result = (%v, %v)", results[1], errs[1])
	}
	if errs[2] != nil || results[2].Data["name"] != "one" {
		t.Fatalf("duplicate d1 result = (%v, %v)", results[2], errs[2])
	}
	if ErrorCode(errs[3]) != CodeDocumentNotFound {
		t.Fatalf("missing doc err = %v, want %s", errs[3], CodeDocumentNotFound)
	}

	snap := client.ReadDiagnostics()
	if snap.BatchExecutions != 1 || snap.BatchedReadCalls != 3 || snap.RequestsAvoidedByBatching != 2 || snap.RequestsAvoidedByCoalescing != 1 {
		t.Fatalf("unexpected batch diagnostics: %+v", snap)
	}
}

func TestWave2ReadCacheDiagnosticsAndInvalidation(t *testing.T) {
	var (
		mu             sync.Mutex
		getCount       int
		docVersion     = "v1"
		docName        = "alpha"
		cacheControl   = "max-age=60"
		lastIfNone     string
		cfHeader       = "MISS"
		send304        bool
		inFlightGate   chan struct{}
		inFlightReady  chan struct{}
		inFlightActive atomic.Int32
	)

	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch {
		case r.Method == http.MethodGet && r.URL.Path == "/databases/app/collections/items/documents/i1":
			mu.Lock()
			getCount++
			gate := inFlightGate
			ready := inFlightReady
			ver := docVersion
			name := docName
			cc := cacheControl
			cf := cfHeader
			do304 := send304
			lastIfNone = r.Header.Get("If-None-Match")
			mu.Unlock()
			if gate != nil {
				if inFlightActive.Add(1) == 1 && ready != nil {
					close(ready)
				}
				<-gate
			}
			w.Header().Set("Cf-Cache-Status", cf)
			w.Header().Set("Cache-Control", cc)
			w.Header().Set("ETag", `"`+ver+`"`)
			if do304 && r.Header.Get("If-None-Match") == `"`+ver+`"` {
				w.WriteHeader(http.StatusNotModified)
				return
			}
			w.Header().Set("Content-Type", "application/json")
			_, _ = w.Write([]byte(`{"id":"i1","createdAt":"2026-01-01T00:00:00.000Z","updatedAt":"2026-01-01T00:00:00.000Z","data":{"name":"` + name + `"}}`))
		case r.Method == http.MethodPatch && r.URL.Path == "/databases/app/collections/items/documents/i1":
			mu.Lock()
			docVersion = "v2"
			docName = "beta"
			mu.Unlock()
			w.Header().Set("Content-Type", "application/json")
			_, _ = w.Write([]byte(`{"id":"i1","createdAt":"2026-01-01T00:00:00.000Z","updatedAt":"2026-01-01T00:00:01.000Z","data":{"name":"beta"}}`))
		case r.Method == http.MethodDelete && r.URL.Path == "/databases/app/collections/items/documents/i1":
			w.Header().Set("Content-Type", "application/json")
			_, _ = w.Write([]byte(`{"deleted":true,"id":"i1"}`))
		case r.Method == http.MethodPost && r.URL.Path == "/databases/app/collections/items/documents":
			w.Header().Set("Content-Type", "application/json")
			w.WriteHeader(http.StatusCreated)
			_, _ = w.Write([]byte(`{"id":"i1","createdAt":"2026-01-01T00:00:00.000Z","updatedAt":"2026-01-01T00:00:02.000Z","data":{"name":"gamma"}}`))
		default:
			w.WriteHeader(http.StatusNotFound)
		}
	}))
	defer srv.Close()

	client, err := NewClient(ClientOptions{
		URL:    srv.URL,
		APIKey: "key-1",
		ReadCache: &ReadCacheOptions{
			Enabled: true,
		},
		Diagnostics: &ReadDiagnosticsOptions{
			CostPerMillionRequestsCents: 100,
		},
	})
	if err != nil {
		t.Fatalf("NewClient failed: %v", err)
	}
	col := client.DB("app").Collection("items")

	d1, err := col.Get(context.Background(), "i1", nil)
	if err != nil || d1.Data["name"] != "alpha" {
		t.Fatalf("first Get = (%v, %v)", d1, err)
	}
	d2, err := col.Get(context.Background(), "i1", nil)
	if err != nil || d2.Data["name"] != "alpha" {
		t.Fatalf("second Get = (%v, %v)", d2, err)
	}
	mu.Lock()
	if getCount != 1 {
		mu.Unlock()
		t.Fatalf("expected 1 origin GET after cache hit, got %d", getCount)
	}
	mu.Unlock()

	other := client.WithToken("tok-other")
	if _, err := other.DB("app").Collection("items").Get(context.Background(), "i1", nil); err != nil {
		t.Fatalf("derived client Get failed: %v", err)
	}
	mu.Lock()
	if getCount != 2 {
		mu.Unlock()
		t.Fatalf("expected derived client token to miss parent cache, getCount=%d", getCount)
	}
	mu.Unlock()

	if _, err := col.Update(context.Background(), "i1", Patch{"name": "beta"}, nil); err != nil {
		t.Fatalf("Update failed: %v", err)
	}
	d3, err := col.Get(context.Background(), "i1", nil)
	if err != nil || d3.Data["name"] != "beta" {
		t.Fatalf("Get after Update = (%v, %v)", d3, err)
	}
	mu.Lock()
	if getCount != 3 {
		mu.Unlock()
		t.Fatalf("expected Get after Update to hit origin, getCount=%d", getCount)
	}
	mu.Unlock()

	if _, err := col.Insert(context.Background(), Document{"id": "i1", "name": "gamma"}); err != nil {
		t.Fatalf("Insert failed: %v", err)
	}
	if _, err := col.Delete(context.Background(), "i1", nil); err != nil {
		t.Fatalf("Delete failed: %v", err)
	}

	mu.Lock()
	cacheControl = "max-age=0"
	send304 = true
	docVersion = "v3"
	docName = "delta"
	cfHeader = "HIT"
	mu.Unlock()

	if _, err := col.Get(context.Background(), "i1", nil); err != nil {
		t.Fatalf("Get for ETag seed failed: %v", err)
	}
	d4, err := col.Get(context.Background(), "i1", nil)
	if err != nil || d4.Data["name"] != "delta" {
		t.Fatalf("Get with 304 revalidation = (%v, %v)", d4, err)
	}
	mu.Lock()
	if lastIfNone != `"v3"` {
		got := lastIfNone
		mu.Unlock()
		t.Fatalf("expected If-None-Match %q, got %q", `"v3"`, got)
	}
	mu.Unlock()

	client.SetToken("tok-new")
	mu.Lock()
	beforePurge := getCount
	cacheControl = "max-age=60"
	send304 = false
	inFlightGate = make(chan struct{})
	inFlightReady = make(chan struct{})
	inFlightActive.Store(0)
	mu.Unlock()

	var wg sync.WaitGroup
	wg.Add(2)
	var concErr1, concErr2 error
	go func() {
		defer wg.Done()
		_, concErr1 = col.Get(context.Background(), "i1", nil)
	}()
	<-inFlightReady
	go func() {
		defer wg.Done()
		_, concErr2 = col.Get(context.Background(), "i1", nil)
	}()
	time.Sleep(20 * time.Millisecond)
	close(inFlightGate)
	wg.Wait()
	if concErr1 != nil || concErr2 != nil {
		t.Fatalf("concurrent Get errors: %v, %v", concErr1, concErr2)
	}
	mu.Lock()
	afterCoalesce := getCount
	inFlightGate = nil
	inFlightReady = nil
	mu.Unlock()
	if afterCoalesce-beforePurge != 1 {
		t.Fatalf("expected concurrent GETs to coalesce to 1 request, got %d", afterCoalesce-beforePurge)
	}

	if err := client.ClearReadCache(context.Background()); err != nil {
		t.Fatalf("ClearReadCache failed: %v", err)
	}

	snap := client.ReadDiagnostics()
	if snap.CacheHits == 0 || snap.CacheMisses == 0 || snap.CacheWrites == 0 ||
		snap.CacheInvalidations == 0 || snap.CacheAuthPurges == 0 ||
		snap.CacheRevalidations == 0 || snap.CacheNotModified == 0 ||
		snap.CFCacheHit == 0 || snap.CFCacheMiss == 0 ||
		snap.RequestsAvoidedByCoalescing == 0 {
		t.Fatalf("expected non-zero diagnostics counters, got %+v", snap)
	}

	client.ResetReadDiagnostics()
	reset := client.ReadDiagnostics()
	if reset.CacheHits != 0 || reset.ReadRequestsSent != 0 || reset.CFCacheHit != 0 || reset.RequestsAvoidedByCoalescing != 0 {
		t.Fatalf("expected diagnostics reset to zero, got %+v", reset)
	}
}

func TestWave2QueueAndJobsBypassReadCache(t *testing.T) {
	var hits atomic.Int32
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Content-Type", "application/json")
		w.Header().Set("Cache-Control", "max-age=300")
		w.Header().Set("ETag", `"static"`)
		switch {
		case r.Method == http.MethodGet && r.URL.Path == "/databases/ops":
			_, _ = w.Write([]byte(`{"name":"ops","regions":["gru"]}`))
		case r.Method == http.MethodGet && strings.HasSuffix(r.URL.Path, "/documents"):
			hits.Add(1)
			_, _ = w.Write([]byte(`{"items":[],"nextCursor":""}`))
		case r.Method == http.MethodGet && strings.HasSuffix(r.URL.Path, "/documents/job-1"):
			hits.Add(1)
			_, _ = w.Write([]byte(`{"id":"job-1","createdAt":"2026-01-01T00:00:00.000Z","updatedAt":"2026-01-01T00:00:00.000Z","data":{"name":"send","payload":{},"status":"scheduled","run_at":1,"slot_at":1,"due_at":1,"attempt":0,"max_attempts":3,"retry_delay_ms":1000,"backoff":"fixed","runs":0}}`))
		default:
			w.WriteHeader(http.StatusNotFound)
		}
	}))
	defer srv.Close()

	client, err := NewClient(ClientOptions{
		URL:    srv.URL,
		APIKey: "ops-key",
		ReadCache: &ReadCacheOptions{
			Enabled: true,
		},
	})
	if err != nil {
		t.Fatalf("NewClient failed: %v", err)
	}
	db := client.DB("ops")
	qc, err := db.Queues(nil)
	if err != nil {
		t.Fatalf("Queues failed: %v", err)
	}
	q, err := QueueOf[map[string]any](qc, "emails")
	if err != nil {
		t.Fatalf("QueueOf failed: %v", err)
	}
	jq := db.Jobs(nil)
	worker := jq.Worker(JobHandlers{
		"send": func(context.Context, json.RawMessage, *JobContext) error { return nil },
	}, nil)

	checkBypass := func(name string, fn func() error) {
		t.Helper()
		before := hits.Load()
		if err := fn(); err != nil {
			t.Fatalf("%s call 1 failed: %v", name, err)
		}
		if err := fn(); err != nil {
			t.Fatalf("%s call 2 failed: %v", name, err)
		}
		if delta := hits.Load() - before; delta != 2 {
			t.Fatalf("%s hit server %d times, want 2 (cache bypass)", name, delta)
		}
	}

	checkBypass("Queue.LeaseMany", func() error {
		_, err := q.LeaseMany(context.Background(), 1, time.Second)
		return err
	})
	checkBypass("Queue.ListDeadLetters", func() error {
		_, err := q.ListDeadLetters(context.Background(), 10, "")
		return err
	})
	checkBypass("JobQueue.Get", func() error {
		_, err := jq.Get(context.Background(), "job-1")
		return err
	})
	checkBypass("JobQueue.List", func() error {
		_, err := jq.List(context.Background(), nil)
		return err
	})
	checkBypass("JobWorker.RunOnce", func() error {
		_, err := worker.RunOnce(context.Background(), time.UnixMilli(1000))
		return err
	})
}

func TestWave2RecoverTransactionsAutomaticAndAtomicWrites(t *testing.T) {
	var (
		mu    sync.Mutex
		steps []string
	)
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		body, _ := io.ReadAll(r.Body)
		w.Header().Set("Content-Type", "application/json")
		if r.URL.Path == "/databases/app/transactions" {
			var payload map[string]any
			_ = json.Unmarshal(body, &payload)
			mu.Lock()
			if _, ok := payload["prepare"]; ok {
				steps = append(steps, "prepare")
				mu.Unlock()
				_, _ = w.Write([]byte(`{"commitTicket":"tkt-1"}`))
				return
			}
			if _, ok := payload["commitTicket"]; ok {
				steps = append(steps, "commitTicket")
				mu.Unlock()
				_, _ = w.Write([]byte(`{"committed":true,"results":[{"op":"Upsert","collection":"users","id":"u1"}]}`))
				return
			}
			steps = append(steps, "direct")
			mu.Unlock()
			_, _ = w.Write([]byte(`{"committed":true,"results":[{"op":"Upsert","collection":"users","id":"u1"}]}`))
			return
		}
		w.WriteHeader(http.StatusNotFound)
	}))
	defer srv.Close()

	apiClient, err := NewClient(ClientOptions{
		URL:                 srv.URL,
		APIKey:              "ak-1",
		RecoverTransactions: true,
	})
	if err != nil {
		t.Fatalf("NewClient failed: %v", err)
	}
	req := TransactionRequest{
		Operations: []TransactionOperation{
			{Op: TxUpsert, Collection: "users", ID: "u1", Data: json.RawMessage(`{"name":"Ada"}`)},
		},
	}
	if _, err := apiClient.DB("app").RunTransaction(context.Background(), req); err != nil {
		t.Fatalf("apiClient RunTransaction failed: %v", err)
	}
	mu.Lock()
	gotAPI := strings.Join(steps, ",")
	steps = nil
	mu.Unlock()
	if gotAPI != "prepare,commitTicket" {
		t.Fatalf("API key RunTransaction steps = %q, want prepare,commitTicket", gotAPI)
	}

	tokClient, err := NewClient(ClientOptions{
		URL:                 srv.URL,
		Token:               "jwt-1",
		RecoverTransactions: true,
	})
	if err != nil {
		t.Fatalf("NewClient failed: %v", err)
	}
	if _, err := tokClient.DB("app").RunTransaction(context.Background(), req); err != nil {
		t.Fatalf("tokClient RunTransaction failed: %v", err)
	}
	mu.Lock()
	gotTok := strings.Join(steps, ",")
	mu.Unlock()
	if gotTok != "direct" {
		t.Fatalf("token RunTransaction steps = %q, want direct", gotTok)
	}

	dropSrv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		hj, ok := w.(http.Hijacker)
		if !ok {
			w.WriteHeader(http.StatusInternalServerError)
			return
		}
		conn, _, err := hj.Hijack()
		if err == nil {
			_ = conn.Close()
		}
	}))
	defer dropSrv.Close()

	dropClient, err := NewClient(ClientOptions{
		URL:         dropSrv.URL,
		APIKey:      "ak-1",
		MaxAttempts: 1,
	})
	if err != nil {
		t.Fatalf("NewClient failed: %v", err)
	}
	db := dropClient.DB("app")
	checkUnknown := func(name string, err error) {
		t.Helper()
		var sdkErr *SdkError
		if !errors.As(err, &sdkErr) || !sdkErr.OutcomeUnknown {
			t.Fatalf("%s expected OutcomeUnknown=true, got %v", name, err)
		}
	}
	_, err = db.CreateCollection(context.Background(), CreateCollectionRequest{Name: "c1", Mode: ModeSchemaless})
	checkUnknown("CreateCollection", err)
	_, err = db.CreateCollections(context.Background(), []CreateCollectionRequest{{Name: "c1", Mode: ModeSchemaless}}, nil)
	checkUnknown("CreateCollections", err)
	_, err = db.RunTransaction(context.Background(), req)
	checkUnknown("RunTransaction", err)
}

func TestWave2LiveQueryCacheAuthEpochRenewal(t *testing.T) {
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Content-Type", "text/event-stream")
		flusher, _ := w.(http.Flusher)
		if flusher != nil {
			flusher.Flush()
		}
		<-r.Context().Done()
	}))
	defer srv.Close()

	client, err := NewClient(ClientOptions{
		URL:   srv.URL,
		Token: "tok-1",
	})
	if err != nil {
		t.Fatalf("NewClient failed: %v", err)
	}
	db := client.DB("app")
	cache := NewLiveQueryCache(db, &LiveCacheOptions{Grace: time.Minute})
	defer cache.Close()

	sub1 := cache.AcquireQuery("orders", nil, "")
	release1 := sub1.Retain()
	defer release1()
	if cache.Size() != 1 || sub1.Handle().Closed() {
		t.Fatalf("expected active subscription before token change")
	}

	client.SetToken("tok-2")
	sub2 := cache.AcquireQuery("orders", nil, "")
	release2 := sub2.Retain()
	defer release2()

	if !sub1.Handle().Closed() {
		t.Fatalf("expected previous handle to be closed after authEpoch renewal")
	}
	if sub2.Handle() == sub1.Handle() || sub2.Handle().Closed() {
		t.Fatalf("expected fresh live handle after authEpoch renewal")
	}
	if cache.Size() != 1 {
		t.Fatalf("cache.Size() = %d, want 1", cache.Size())
	}

	client.SetToken("tok-3")
	_ = cache.Mutate()
	if !sub2.Handle().Closed() {
		t.Fatalf("expected sub2 handle to be closed when Mutate renews stale pools")
	}
	if cache.Size() != 0 {
		t.Fatalf("expected cache.Size() == 0 after Mutate renewal, got %d", cache.Size())
	}
}
