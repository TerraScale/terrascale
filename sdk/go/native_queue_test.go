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

func newTestQueueClient(t *testing.T, handler http.HandlerFunc) (*NativeQueue, func()) {
	t.Helper()
	srv := httptest.NewServer(handler)
	client, err := NewClient(ClientOptions{URL: srv.URL, APIKey: "ts_key_test", MaxAttempts: 1})
	if err != nil {
		srv.Close()
		t.Fatal(err)
	}
	return client.DB("main").Queue("jobs"), srv.Close
}

func writeJSON(w http.ResponseWriter, status int, body string) {
	w.Header().Set("Content-Type", "application/json")
	w.WriteHeader(status)
	_, _ = io.WriteString(w, body)
}

func TestNativeQueueWireRoundTripAndAckBatch(t *testing.T) {
	var seen []string
	var sentBodies []string
	q, closeSrv := newTestQueueClient(t, func(w http.ResponseWriter, r *http.Request) {
		raw, _ := io.ReadAll(r.Body)
		seen = append(seen, r.Method+" "+r.URL.Path)
		sentBodies = append(sentBodies, string(raw))
		switch r.URL.Path {
		case "/databases/main/queues/jobs/send":
			writeJSON(w, 200, `{"id":"m1","duplicate":false}`)
		case "/databases/main/queues/jobs/batch":
			writeJSON(w, 200, `{"messages":[{"id":"m1","duplicate":false},{"id":"m2","duplicate":true}]}`)
		case "/databases/main/queues/jobs/receive":
			writeJSON(w, 200, `{"messages":[{"id":"m1","body":{"k":"v\"1"},"group":"g1","attempt":2,"enqueuedAt":"2026-01-01T00:00:00Z","lease":"l1","expiresAt":"2026-01-01T00:00:30Z"},{"id":"m2","body":null,"attempt":1,"enqueuedAt":"2026-01-01T00:00:00Z","lease":"l2","expiresAt":"2026-01-01T00:00:30Z"}]}`)
		case "/databases/main/queues/jobs/ack":
			writeJSON(w, 200, `{"id":"m1","expiresAt":null}`)
		case "/databases/main/queues/jobs/ack/batch":
			writeJSON(w, 200, `{"acknowledged":1,"lost":["m2"]}`)
		case "/databases/main/queues/jobs/retry":
			writeJSON(w, 200, `{"id":"m1"}`)
		case "/databases/main/queues/jobs/extend":
			writeJSON(w, 200, `{"id":"m1","expiresAt":"2026-01-01T00:01:00Z"}`)
		default:
			writeJSON(w, 404, `{"code":"not_found","message":"nope"}`)
		}
	})
	defer closeSrv()

	ctx := t.Context()
	sent, err := q.Send(ctx, map[string]string{"a": "b"}, nil)
	if err != nil || sent.ID != "m1" || sent.Duplicate {
		t.Fatalf("send: %+v %v", sent, err)
	}
	if sentBodies[0] != `{"body":{"a":"b"}}` {
		t.Fatalf("unexpected send body: %s", sentBodies[0])
	}

	batch, err := q.SendBatch(ctx, []QueueMessage{{Body: json.RawMessage(`{"n":1}`)}, {Body: map[string]int{"n": 2}}})
	if err != nil || len(batch) != 2 || batch[1].ID != "m2" || !batch[1].Duplicate {
		t.Fatalf("batch: %+v %v", batch, err)
	}
	if sentBodies[1] != `{"messages":[{"body":{"n":1}},{"body":{"n":2}}]}` {
		t.Fatalf("unexpected batch body: %s", sentBodies[1])
	}

	limit := 2
	ds, err := q.Receive(ctx, &ReceiveOptions{Limit: &limit, Wait: 5 * time.Second, Visibility: 30 * time.Second})
	if err != nil || len(ds) != 2 || ds[0].ID != "m1" || ds[0].Group != "g1" || ds[0].Attempt != 2 {
		t.Fatalf("receive: %+v %v", ds, err)
	}
	var obj map[string]string
	if err := ds[0].Decode(&obj); err != nil || obj["k"] != `v"1` {
		t.Fatalf("decode: %+v %v", obj, err)
	}
	if string(ds[1].Body) != "null" {
		t.Fatalf("null body got %q", string(ds[1].Body))
	}

	if _, err := q.Ack(ctx, "m1", "l1"); err != nil {
		t.Fatal(err)
	}
	ackRes, err := q.AckBatch(ctx, []AckMessage{{ID: "m1", Lease: "l1"}, {ID: "m2", Lease: "l2"}})
	if err != nil || ackRes.Acknowledged != 1 || len(ackRes.Lost) != 1 || ackRes.Lost[0] != "m2" {
		t.Fatalf("ackBatch: %+v %v", ackRes, err)
	}
	if _, err := q.AckBatch(ctx, nil); err == nil {
		t.Fatal("expected error for empty ack batch")
	}
	if _, err := q.AckBatch(ctx, make([]AckMessage, MaxQueueBatchMessages+1)); err == nil {
		t.Fatal("expected error for oversized ack batch")
	}
	if _, err := q.AckBatch(ctx, []AckMessage{{ID: "m1", Lease: ""}}); err == nil {
		t.Fatal("expected error for empty lease")
	}
	if _, err := q.Retry(ctx, "m1", "l1", 2*time.Second, "boom"); err != nil {
		t.Fatal(err)
	}
	ext, err := q.Extend(ctx, "m1", "l1", 45*time.Second)
	if err != nil || ext.ExpiresAt == "" {
		t.Fatalf("extend: %+v %v", ext, err)
	}
	if len(seen) != 7 {
		t.Fatalf("unexpected call count %d: %v", len(seen), seen)
	}
}

func TestNativeQueueConsumeBatchAckRetryPanicAndStop(t *testing.T) {
	var mu sync.Mutex
	var batchIdx int
	var acked []string
	var retried []string
	var ackBatchSizes []int
	var extendCalls atomic.Int64
	inHandler := make(chan string, 16)
	releaseHandler := make(chan struct{})
	delivered := []string{"ok1", "ok2", "fail1", "panic1", "slow1"}

	q, closeSrv := newTestQueueClient(t, func(w http.ResponseWriter, r *http.Request) {
		raw, _ := io.ReadAll(r.Body)
		switch r.URL.Path {
		case "/databases/main/queues/jobs/receive":
			mu.Lock()
			idx := batchIdx
			batchIdx++
			mu.Unlock()
			if idx == 0 {
				var sb strings.Builder
				sb.WriteString(`{"messages":[`)
				for i, id := range delivered {
					if i > 0 {
						sb.WriteByte(',')
					}
					sb.WriteString(`{"id":"` + id + `","body":{"id":"` + id + `"},"attempt":1,"enqueuedAt":"2026-01-01T00:00:00Z","lease":"L-` + id + `","expiresAt":"2026-01-01T00:00:01Z"}`)
				}
				sb.WriteString(`]}`)
				writeJSON(w, 200, sb.String())
				return
			}
			<-r.Context().Done()
		case "/databases/main/queues/jobs/ack/batch":
			var req struct {
				Messages []AckMessage `json:"messages"`
			}
			_ = json.Unmarshal(raw, &req)
			mu.Lock()
			ackBatchSizes = append(ackBatchSizes, len(req.Messages))
			for _, m := range req.Messages {
				acked = append(acked, m.ID)
			}
			mu.Unlock()
			writeJSON(w, 200, `{"acknowledged":`+string(rune('0'+len(req.Messages)))+`,"lost":[]}`)
		case "/databases/main/queues/jobs/retry":
			var req struct {
				ID    string `json:"id"`
				Error string `json:"error"`
			}
			_ = json.Unmarshal(raw, &req)
			mu.Lock()
			retried = append(retried, req.ID+":"+req.Error)
			mu.Unlock()
			writeJSON(w, 200, `{"id":"`+req.ID+`"}`)
		case "/databases/main/queues/jobs/extend":
			extendCalls.Add(1)
			writeJSON(w, 200, `{"id":"slow1","expiresAt":"2026-01-01T00:00:05Z"}`)
		default:
			writeJSON(w, 404, `{"code":"not_found","message":"nope"}`)
		}
	})
	defer closeSrv()

	ctx, cancel := context.WithCancel(t.Context())
	done := make(chan error, 1)
	go func() {
		done <- q.Consume(ctx, func(hctx context.Context, d *QueueDelivery) error {
			inHandler <- d.ID
			switch d.ID {
			case "fail1":
				return errors.New("bad input")
			case "panic1":
				panic("kaboom")
			case "slow1":
				<-releaseHandler
				return nil
			default:
				return nil
			}
		}, &ConsumeOptions{
			Batch:       5,
			Concurrency: 5,
			Wait:        5 * time.Second,
			Visibility:  time.Second,
		})
	}()

	for range len(delivered) {
		<-inHandler
	}
	time.Sleep(650 * time.Millisecond)
	cancel()
	close(releaseHandler)
	if err := <-done; err != nil {
		t.Fatal(err)
	}
	if extendCalls.Load() == 0 {
		t.Fatal("expected lease renewal for slow1")
	}
	mu.Lock()
	defer mu.Unlock()
	if len(acked) != 3 {
		t.Fatalf("expected 3 acked, got %v (sizes=%v)", acked, ackBatchSizes)
	}
	for _, id := range acked {
		if id == "fail1" || id == "panic1" {
			t.Fatalf("acked non-succeeding message %s", id)
		}
	}
	if len(retried) != 2 {
		t.Fatalf("expected 2 retried, got %v", retried)
	}
}

func TestNativeQueueConsumePrefetchedRenewedAndNotAckedOnStop(t *testing.T) {
	var mu sync.Mutex
	var batchIdx int
	var extended []string
	var acked []string
	blockerStarted := make(chan struct{})
	releaseBlocker := make(chan struct{})

	q, closeSrv := newTestQueueClient(t, func(w http.ResponseWriter, r *http.Request) {
		raw, _ := io.ReadAll(r.Body)
		switch r.URL.Path {
		case "/databases/main/queues/jobs/receive":
			mu.Lock()
			idx := batchIdx
			batchIdx++
			mu.Unlock()
			switch idx {
			case 0:
				writeJSON(w, 200, `{"messages":[{"id":"m1","body":{},"attempt":1,"enqueuedAt":"2026-01-01T00:00:00Z","lease":"l1","expiresAt":"2026-01-01T00:00:01Z"},{"id":"m2","body":{},"attempt":1,"enqueuedAt":"2026-01-01T00:00:00Z","lease":"l2","expiresAt":"2026-01-01T00:00:01Z"}]}`)
			default:
				<-r.Context().Done()
			}
		case "/databases/main/queues/jobs/extend":
			var req struct {
				ID string `json:"id"`
			}
			_ = json.Unmarshal(raw, &req)
			mu.Lock()
			extended = append(extended, req.ID)
			mu.Unlock()
			writeJSON(w, 200, `{"id":"`+req.ID+`","expiresAt":"2026-01-01T00:00:05Z"}`)
		case "/databases/main/queues/jobs/ack/batch":
			var req struct {
				Messages []AckMessage `json:"messages"`
			}
			_ = json.Unmarshal(raw, &req)
			mu.Lock()
			for _, m := range req.Messages {
				acked = append(acked, m.ID)
			}
			mu.Unlock()
			writeJSON(w, 200, `{"acknowledged":1,"lost":[]}`)
		}
	})
	defer closeSrv()

	ctx, cancel := context.WithCancel(t.Context())
	done := make(chan error, 1)
	go func() {
		done <- q.Consume(ctx, func(hctx context.Context, d *QueueDelivery) error {
			if d.ID == "m1" {
				close(blockerStarted)
				<-releaseBlocker
			}
			return nil
		}, &ConsumeOptions{
			Batch:       2,
			Concurrency: 1,
			Wait:        5 * time.Second,
			Visibility:  time.Second,
		})
	}()

	<-blockerStarted
	time.Sleep(650 * time.Millisecond)
	cancel()
	close(releaseBlocker)
	if err := <-done; err != nil {
		t.Fatal(err)
	}
	mu.Lock()
	defer mu.Unlock()
	sawM2 := false
	for _, id := range extended {
		if id == "m2" {
			sawM2 = true
		}
	}
	if !sawM2 {
		t.Fatalf("prefetched message m2 was not renewed, extended=%v", extended)
	}
	if len(acked) != 1 || acked[0] != "m1" {
		t.Fatalf("expected only m1 acked on stop, got %v", acked)
	}
}

func TestNativeQueueConsumeLeaseLostCancelsHandler(t *testing.T) {
	var acked, retried atomic.Int64
	var receivedOnce atomic.Bool
	srvStop := make(chan struct{})
	q, closeSrv := newTestQueueClient(t, func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/databases/main/queues/jobs/receive":
			if receivedOnce.CompareAndSwap(false, true) {
				writeJSON(w, 200, `{"messages":[{"id":"lost1","body":{},"attempt":1,"enqueuedAt":"2026-01-01T00:00:00Z","lease":"ll1","expiresAt":"2026-01-01T00:00:01Z"}]}`)
				return
			}
			select {
			case <-r.Context().Done():
			case <-srvStop:
			}
		case "/databases/main/queues/jobs/extend":
			writeJSON(w, 409, `{"code":"lease_lost","message":"gone"}`)
		case "/databases/main/queues/jobs/ack/batch":
			acked.Add(1)
			writeJSON(w, 200, `{"acknowledged":1,"lost":[]}`)
		case "/databases/main/queues/jobs/retry":
			retried.Add(1)
			writeJSON(w, 200, `{"id":"lost1"}`)
		}
	})
	defer func() {
		close(srvStop)
		closeSrv()
	}()

	ctx, cancel := context.WithCancel(t.Context())
	sawCancel := make(chan struct{})
	defer cancel()
	done := make(chan error, 1)
	go func() {
		done <- q.Consume(ctx, func(hctx context.Context, d *QueueDelivery) error {
			<-hctx.Done()
			close(sawCancel)
			cancel()
			return nil
		}, &ConsumeOptions{
			Batch:       1,
			Concurrency: 1,
			Wait:        5 * time.Second,
			Visibility:  time.Second,
		})
	}()

	select {
	case <-sawCancel:
	case <-time.After(3 * time.Second):
		cancel()
		t.Fatal("handler context was not canceled on lease_lost")
	}
	if err := <-done; err != nil {
		t.Fatal(err)
	}
	if acked.Load() != 0 || retried.Load() != 0 {
		t.Fatalf("expected 0 acks and 0 retries on lease_lost, got acked=%d retried=%d", acked.Load(), retried.Load())
	}
}
