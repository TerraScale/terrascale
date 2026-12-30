package terrascale

import (
	"context"
	"encoding/json"
	"errors"
	"io"
	"net/http"
	"net/http/httptest"
	"runtime"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"
)

func TestNativeQueueAutoBatchDoesNotMixDedupOrOptions(t *testing.T) {
	var mu sync.Mutex
	var batches [][]map[string]any
	gate := make(chan struct{})
	var inFlight atomic.Int32
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		raw, _ := io.ReadAll(r.Body)
		if strings.HasSuffix(r.URL.Path, "/send") {
			if inFlight.Add(1) <= maxAutoBatchInFlight {
				<-gate
			}
			writeJSON(w, 200, `{"id":"s1","duplicate":false}`)
			return
		}
		var req struct {
			Messages []map[string]any `json:"messages"`
		}
		_ = json.Unmarshal(raw, &req)
		mu.Lock()
		batches = append(batches, req.Messages)
		mu.Unlock()
		var sb strings.Builder
		sb.WriteString(`{"messages":[`)
		for i := range req.Messages {
			if i > 0 {
				sb.WriteByte(',')
			}
			sb.WriteString(`{"id":"b` + strconv.Itoa(i) + `","duplicate":false}`)
		}
		sb.WriteString(`]}`)
		writeJSON(w, 200, sb.String())
	}))
	defer srv.Close()

	client, err := NewClient(ClientOptions{URL: srv.URL, APIKey: "k1", MaxAttempts: 1})
	if err != nil {
		t.Fatal(err)
	}
	defer client.Close()
	q := client.DB("main").Queue("jobs")

	ctx := t.Context()
	var wg sync.WaitGroup
	for i := range maxAutoBatchInFlight + 8 {
		wg.Add(1)
		go func(i int) {
			defer wg.Done()
			var opts *SendOptions
			if i%2 == 0 {
				opts = &SendOptions{DeduplicationID: "d" + strconv.Itoa(i)}
			}
			if _, err := q.Send(ctx, map[string]int{"i": i}, opts); err != nil {
				t.Errorf("send %d: %v", i, err)
			}
		}(i)
	}
	time.Sleep(50 * time.Millisecond)
	close(gate)
	wg.Wait()

	mu.Lock()
	defer mu.Unlock()
	for bi, batch := range batches {
		hasDedup := 0
		noDedup := 0
		for _, m := range batch {
			if _, ok := m["deduplicationId"]; ok {
				hasDedup++
			} else {
				noDedup++
			}
		}
		if hasDedup > 0 && noDedup > 0 {
			t.Fatalf("batch %d mixed dedup and non-dedup: %+v", bi, batch)
		}
	}
}

func TestNativeQueueAutoBatchFallbackAndErrors(t *testing.T) {
	var batchCalls, singleCalls atomic.Int64
	gate := make(chan struct{})
	var started atomic.Int32
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		raw, _ := io.ReadAll(r.Body)
		if strings.HasSuffix(r.URL.Path, "/batch") {
			batchCalls.Add(1)
			writeJSON(w, 400, `{"code":"validation_error","message":"bad"}`)
			return
		}
		if started.Add(1) <= maxAutoBatchInFlight {
			<-gate
		}
		singleCalls.Add(1)
		var req struct {
			Body map[string]any `json:"body"`
		}
		_ = json.Unmarshal(raw, &req)
		if req.Body["bad"] == true {
			writeJSON(w, 400, `{"code":"validation_error","message":"bad item"}`)
			return
		}
		writeJSON(w, 200, `{"id":"ok","duplicate":false}`)
	}))
	defer srv.Close()

	client, err := NewClient(ClientOptions{URL: srv.URL, APIKey: "k1", MaxAttempts: 1})
	if err != nil {
		t.Fatal(err)
	}
	defer client.Close()
	q := client.DB("main").Queue("jobs")

	var okCount, errCount atomic.Int64
	var wg sync.WaitGroup
	for i := range maxAutoBatchInFlight + 12 {
		wg.Add(1)
		go func(i int) {
			defer wg.Done()
			body := map[string]any{"i": i}
			if i == 10 {
				body["bad"] = true
			}
			_, err := q.Send(t.Context(), body, nil)
			if err != nil {
				errCount.Add(1)
			} else {
				okCount.Add(1)
			}
		}(i)
	}
	time.Sleep(50 * time.Millisecond)
	close(gate)
	wg.Wait()
	if okCount.Load() != maxAutoBatchInFlight+11 || errCount.Load() != 1 {
		t.Fatalf("expected all but one ok / 1 err, got %d / %d (batch=%d single=%d)", okCount.Load(), errCount.Load(), batchCalls.Load(), singleCalls.Load())
	}
}

func TestNativeQueueAutoBatchDisableAndClose(t *testing.T) {
	gate := make(chan struct{})
	var batchCalls atomic.Int64
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if strings.HasSuffix(r.URL.Path, "/batch") {
			batchCalls.Add(1)
		}
		<-gate
		writeJSON(w, 200, `{"id":"ok","duplicate":false}`)
	}))
	defer srv.Close()

	client, err := NewClient(ClientOptions{URL: srv.URL, APIKey: "k1", MaxAttempts: 1})
	if err != nil {
		t.Fatal(err)
	}
	q := client.DB("main").Queue("jobs")
	baseG := runtime.NumGoroutine()
	var wg sync.WaitGroup
	var aborted atomic.Int64
	for range maxAutoBatchInFlight + 8 {
		wg.Add(1)
		go func() {
			defer wg.Done()
			if _, err := q.Send(t.Context(), map[string]int{"a": 1}, nil); err != nil {
				if ErrorCode(err) == CodeAborted {
					aborted.Add(1)
				}
			}
		}()
	}
	time.Sleep(40 * time.Millisecond)
	closeDone := make(chan struct{})
	go func() {
		_ = client.Close()
		close(closeDone)
	}()
	time.Sleep(20 * time.Millisecond)
	close(gate)
	<-closeDone
	wg.Wait()
	if aborted.Load() == 0 {
		t.Fatal("expected queued waiters to abort on client.Close()")
	}
	if _, err := q.Send(t.Context(), map[string]int{"a": 1}, nil); ErrorCode(err) != CodeAborted {
		t.Fatalf("expected aborted after close, got %v", err)
	}
	if batchCalls.Load() != 0 {
		t.Fatalf("expected 0 batch calls after close, got %d", batchCalls.Load())
	}
	time.Sleep(30 * time.Millisecond)
	srv.CloseClientConnections()
	deadline := time.Now().Add(time.Second)
	for time.Now().Before(deadline) && runtime.NumGoroutine() > baseG+4 {
		time.Sleep(10 * time.Millisecond)
	}
	if g := runtime.NumGoroutine(); g > baseG+4 {
		t.Fatalf("goroutine leak: before=%d after=%d", baseG, g)
	}
}

func TestNativeQueueValidationAndMetricsEndpoints(t *testing.T) {
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/queues":
			writeJSON(w, 200, `{"projectId":"p1","queues":[]}`)
		case "/projects/p1/queues":
			writeJSON(w, 200, `{"projectId":"p1","queues":[]}`)
		case "/queue-metrics":
			writeJSON(w, 200, `{"projectId":"p1","range":"1h","totals":{"waitMs":{},"processMs":{}},"previousTotals":{"waitMs":{},"processMs":{}},"series":[],"topByVolume":[],"topByFailures":[],"topByWaitingTime":[]}`)
		case "/databases/main/queues/jobs/metrics":
			writeJSON(w, 200, `{"projectId":"p1","database":"main","queue":"jobs","range":"1h","totals":{"waitMs":{},"processMs":{}},"previousTotals":{"waitMs":{},"processMs":{}},"series":[]}`)
		case "/databases/main/queues/jobs/errors":
			writeJSON(w, 200, `{"projectId":"p1","database":"main","queue":"jobs","scanned":0,"truncated":false,"groups":[]}`)
		case "/databases/main/queues/jobs/receive":
			raw, _ := io.ReadAll(r.Body)
			if !strings.Contains(string(raw), `"waitMs":1`) {
				writeJSON(w, 400, `{"code":"validation_error","message":"expected waitMs:1"}`)
				return
			}
			writeJSON(w, 200, `{"messages":[]}`)
		default:
			writeJSON(w, 404, `{"code":"not_found","message":"nope"}`)
		}
	}))
	defer srv.Close()

	client, err := NewClient(ClientOptions{URL: srv.URL, APIKey: "k1", MaxAttempts: 1, AutoBatch: Bool(false)})
	if err != nil {
		t.Fatal(err)
	}
	defer client.Close()
	q := client.DB("main").Queue("jobs")
	ctx := t.Context()

	if _, err := q.Send(ctx, json.RawMessage(`{bad`), nil); err == nil {
		t.Fatal("expected error for invalid json.RawMessage")
	}
	if _, err := q.Send(ctx, map[string]int{"a": 1}, &SendOptions{DeduplicationID: strings.Repeat("d", 129)}); err == nil {
		t.Fatal("expected error for long deduplicationId")
	}
	if _, err := q.Send(ctx, map[string]int{"a": 1}, &SendOptions{Group: strings.Repeat("g", 129)}); err == nil {
		t.Fatal("expected error for long group")
	}
	if _, err := q.Replay(ctx, ReplayRequest{IDs: []string{"ok", ""}}); err == nil {
		t.Fatal("expected error for empty id in replay ids")
	}
	if _, err := q.Receive(ctx, &ReceiveOptions{Wait: 500 * time.Microsecond}); err != nil {
		t.Fatalf("sub-ms waitMs rounding failed: %v", err)
	}
	if _, err := client.ListProjectQueues(ctx, &ProjectQueuesOptions{Sort: "bad"}); err == nil {
		t.Fatal("expected error for invalid sort")
	}
	if _, err := client.ListProjectQueues(ctx, &ProjectQueuesOptions{Limit: Int(10)}); err != nil {
		t.Fatal(err)
	}
	if _, err := client.Projects().ListQueues(ctx, "p1", nil); err != nil {
		t.Fatal(err)
	}
	if _, err := client.GetProjectQueueMetrics(ctx, &ProjectQueueMetricsOptions{Range: "1h"}); err != nil {
		t.Fatal(err)
	}
	if _, err := q.Metrics(ctx, "1h"); err != nil {
		t.Fatal(err)
	}
	if _, err := q.Errors(ctx); err != nil {
		t.Fatal(err)
	}
	var txErr error
	tx := client.DB("main").BeginTransaction()
	tx.Enqueue("jobs", map[string]int{"a": 1}, &SendOptions{Group: strings.Repeat("g", 129)})
	txErr = tx.ValidationError()
	if txErr == nil {
		t.Fatal("expected tx enqueue validation error for long group")
	}
	_ = errors.Is(txErr, txErr)
}

func TestNativeQueueAutoBatchMidFlightCancelOnlyCancelsCaller(t *testing.T) {
	gate := make(chan struct{})
	batchStarted := make(chan struct{})
	batchRelease := make(chan struct{})
	var reqCount atomic.Int64
	var startedOnce sync.Once
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		n := reqCount.Add(1)
		if n <= maxAutoBatchInFlight {
			<-gate
		}
		if strings.HasSuffix(r.URL.Path, "/batch") {
			raw, _ := io.ReadAll(r.Body)
			var req struct {
				Messages []json.RawMessage `json:"messages"`
			}
			_ = json.Unmarshal(raw, &req)
			var sb strings.Builder
			sb.WriteString(`{"messages":[`)
			for i := range req.Messages {
				if i > 0 {
					sb.WriteByte(',')
				}
				sb.WriteString(`{"id":"m` + strconv.Itoa(i) + `","duplicate":false}`)
			}
			sb.WriteString(`]}`)
			startedOnce.Do(func() { close(batchStarted) })
			<-batchRelease
			writeJSON(w, 200, sb.String())
			return
		}
		writeJSON(w, 200, `{"id":"s","duplicate":false}`)
	}))
	defer srv.Close()

	client, err := NewClient(ClientOptions{URL: srv.URL, APIKey: "k1", MaxAttempts: 1})
	if err != nil {
		t.Fatal(err)
	}
	defer client.Close()
	q := client.DB("main").Queue("jobs")

	cctx, cancel := context.WithCancel(t.Context())
	var wg sync.WaitGroup
	var okCount, cancelCount atomic.Int64
	var slotWait sync.WaitGroup
	slotWait.Add(maxAutoBatchInFlight)
	for i := range maxAutoBatchInFlight {
		wg.Add(1)
		go func(i int) {
			defer wg.Done()
			slotWait.Done()
			if _, err := q.Send(t.Context(), map[string]int{"i": i}, nil); err != nil {
				t.Errorf("unexpected error i=%d: %v", i, err)
			} else {
				okCount.Add(1)
			}
		}(i)
	}
	slotWait.Wait()
	for i := maxAutoBatchInFlight; i < maxAutoBatchInFlight+6; i++ {
		wg.Add(1)
		go func(i int) {
			defer wg.Done()
			ctx := t.Context()
			if i == maxAutoBatchInFlight+1 {
				ctx = cctx
			}
			_, err := q.Send(ctx, map[string]int{"i": i}, nil)
			if err != nil {
				if errors.Is(err, context.Canceled) {
					cancelCount.Add(1)
				} else {
					t.Errorf("unexpected error i=%d: %v", i, err)
				}
			} else {
				okCount.Add(1)
			}
		}(i)
	}
	time.Sleep(30 * time.Millisecond)
	close(gate)
	<-batchStarted
	cancel()
	time.Sleep(20 * time.Millisecond)
	close(batchRelease)
	wg.Wait()
	if cancelCount.Load() != 1 || okCount.Load() != maxAutoBatchInFlight+5 {
		t.Fatalf("expected all but one ok / 1 cancelled, got %d / %d", okCount.Load(), cancelCount.Load())
	}
}
