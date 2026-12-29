package terrascale

import (
	"context"
	"encoding/json"
	"io"
	"net/http"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"
)

func TestConsumeEmptyQueueHasSingleWaitingRequest(t *testing.T) {
	var waitZero atomic.Int64
	var active atomic.Int64
	var maxActive atomic.Int64
	entered := make(chan struct{}, 4)

	q, closeSrv := newTestQueueClient(t, func(w http.ResponseWriter, r *http.Request) {
		raw, _ := io.ReadAll(r.Body)
		var req struct {
			WaitMs int64 `json:"waitMs"`
		}
		_ = json.Unmarshal(raw, &req)
		if req.WaitMs == 0 {
			waitZero.Add(1)
		}
		cur := active.Add(1)
		for {
			prev := maxActive.Load()
			if cur <= prev || maxActive.CompareAndSwap(prev, cur) {
				break
			}
		}
		entered <- struct{}{}
		<-r.Context().Done()
		active.Add(-1)
	})
	defer closeSrv()

	ctx, cancel := context.WithCancel(t.Context())
	done := make(chan error, 1)
	go func() {
		done <- q.Consume(ctx, func(context.Context, *QueueDelivery) error { return nil }, &ConsumeOptions{
			Concurrency: 8,
			Wait:        5 * time.Second,
		})
	}()

	<-entered
	time.Sleep(100 * time.Millisecond)
	cancel()
	if err := <-done; err != nil {
		t.Fatal(err)
	}
	if maxActive.Load() != 1 || waitZero.Load() != 0 {
		t.Fatalf("expected exactly 1 waiting request and 0 waitMs=0 polls, got maxActive=%d waitZero=%d", maxActive.Load(), waitZero.Load())
	}
}

func TestConsumeObserveCASPreservesSlowSample(t *testing.T) {
	c := &consumer{base: 2, ceiling: 500, concurrency: 1}
	c.observe(time.Millisecond)
	var wg sync.WaitGroup
	for range 16 {
		wg.Add(1)
		go func() {
			defer wg.Done()
			for range 100 {
				c.observe(100 * time.Microsecond)
			}
		}()
	}
	wg.Add(1)
	go func() {
		defer wg.Done()
		c.observe(2 * time.Second)
	}()
	wg.Wait()
	if c.handlerNanos.Load() <= 0 {
		t.Fatalf("handlerNanos must stay positive, got %d", c.handlerNanos.Load())
	}
	c2 := &consumer{base: 4, ceiling: 500, concurrency: 2}
	c2.observe(100 * time.Microsecond)
	if capFast := c2.capacity(); capFast != 500 {
		t.Fatalf("expected fast handler capacity 500, got %d", capFast)
	}
	c2.observe(2 * time.Second)
	if capSlow := c2.capacity(); capSlow != 4 {
		t.Fatalf("expected slow handler to shrink capacity to base 4, got %d", capSlow)
	}
}

func TestConsumeStopWhileReceivingAndNoRetryOnUnstarted(t *testing.T) {
	var acks, retries atomic.Int64
	recvReturned := make(chan struct{})
	q, closeSrv := newTestQueueClient(t, func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/databases/main/queues/jobs/receive":
			var sb strings.Builder
			sb.WriteString(`{"messages":[`)
			for i := range 20 {
				if i > 0 {
					sb.WriteByte(',')
				}
				sb.WriteString(`{"id":"u` + strconv.Itoa(i) + `","body":{},"attempt":1,"enqueuedAt":"2026-01-01T00:00:00Z","lease":"l` + strconv.Itoa(i) + `","expiresAt":"2026-01-01T00:00:30Z"}`)
			}
			sb.WriteString(`]}`)
			select {
			case <-recvReturned:
			default:
				close(recvReturned)
			}
			writeJSON(w, 200, sb.String())
		case "/databases/main/queues/jobs/ack/batch":
			acks.Add(1)
			writeJSON(w, 200, `{"acknowledged":1,"lost":[]}`)
		case "/databases/main/queues/jobs/retry":
			retries.Add(1)
			writeJSON(w, 200, `{"id":"u0"}`)
		}
	})
	defer closeSrv()

	ctx, cancel := context.WithCancel(t.Context())
	done := make(chan error, 1)
	go func() {
		done <- q.Consume(ctx, func(hctx context.Context, d *QueueDelivery) error {
			cancel()
			return nil
		}, &ConsumeOptions{
			Batch:               20,
			Concurrency:         1,
			Wait:                time.Second,
			Visibility:          30 * time.Second,
			DisableLeaseRenewal: true,
		})
	}()

	<-recvReturned
	if err := <-done; err != nil {
		t.Fatal(err)
	}
	if retries.Load() != 0 {
		t.Fatalf("expected 0 retries for unstarted buffered messages on stop, got %d", retries.Load())
	}
	if acks.Load() > 1 {
		t.Fatalf("expected at most 1 ack after immediate stop, got %d", acks.Load())
	}
}

func TestConsumeReceiveErrorsBackoffAndDrainBuffered(t *testing.T) {
	var recvCalls atomic.Int64
	var acked atomic.Int64
	var errSeen atomic.Int64
	q, closeSrv := newTestQueueClient(t, func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/databases/main/queues/jobs/receive":
			n := recvCalls.Add(1)
			if n == 1 {
				writeJSON(w, 200, `{"messages":[{"id":"m1","body":{},"attempt":1,"enqueuedAt":"2026-01-01T00:00:00Z","lease":"l1","expiresAt":"2026-01-01T00:00:30Z"}]}`)
				return
			}
			if n == 2 {
				writeJSON(w, 503, `{"code":"service_unavailable","message":"busy"}`)
				return
			}
			writeJSON(w, 404, `{"code":"queue_not_found","message":"gone"}`)
		case "/databases/main/queues/jobs/ack/batch":
			acked.Add(1)
			writeJSON(w, 200, `{"acknowledged":1,"lost":[]}`)
		}
	})
	defer closeSrv()

	err := q.Consume(t.Context(), func(context.Context, *QueueDelivery) error {
		return nil
	}, &ConsumeOptions{
		Batch:               5,
		Concurrency:         2,
		Wait:                time.Second,
		DisableLeaseRenewal: true,
		OnError: func(error) {
			errSeen.Add(1)
		},
	})
	if ErrorCode(err) != "queue_not_found" {
		t.Fatalf("expected queue_not_found error, got %v", err)
	}
	if acked.Load() != 1 {
		t.Fatalf("expected buffered m1 to be drained and acked, got %d", acked.Load())
	}
	if errSeen.Load() == 0 {
		t.Fatal("expected retryable 503 error to be reported via OnError")
	}
}

func TestConsumeAckRuleImmediateFirstThenCoalesceTo100(t *testing.T) {
	var mu sync.Mutex
	var sizes []int
	firstIn := make(chan struct{})
	releaseFirst := make(chan struct{})
	var calls atomic.Int64
	var sent atomic.Bool

	q, closeSrv := newTestQueueClient(t, func(w http.ResponseWriter, r *http.Request) {
		raw, _ := io.ReadAll(r.Body)
		switch r.URL.Path {
		case "/databases/main/queues/jobs/receive":
			if sent.CompareAndSwap(false, true) {
				var sb strings.Builder
				sb.WriteString(`{"messages":[`)
				for i := range 101 {
					if i > 0 {
						sb.WriteByte(',')
					}
					sb.WriteString(`{"id":"a` + strconv.Itoa(i) + `","body":{},"attempt":1,"enqueuedAt":"2026-01-01T00:00:00Z","lease":"la` + strconv.Itoa(i) + `","expiresAt":"2026-01-01T00:00:30Z"}`)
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
			sizes = append(sizes, len(req.Messages))
			mu.Unlock()
			if calls.Add(1) == 1 {
				close(firstIn)
				<-releaseFirst
			}
			writeJSON(w, 200, `{"acknowledged":`+strconv.Itoa(len(req.Messages))+`,"lost":[]}`)
		}
	})
	defer closeSrv()

	ctx, cancel := context.WithCancel(t.Context())
	var seen atomic.Int64
	done := make(chan error, 1)
	go func() {
		done <- q.Consume(ctx, func(context.Context, *QueueDelivery) error {
			if seen.Add(1) == 101 {
				cancel()
			}
			return nil
		}, &ConsumeOptions{
			Concurrency:         64,
			Wait:                time.Second,
			DisableLeaseRenewal: true,
		})
	}()

	<-firstIn
	time.Sleep(40 * time.Millisecond)
	close(releaseFirst)
	if err := <-done; err != nil {
		t.Fatal(err)
	}
	mu.Lock()
	defer mu.Unlock()
	total := 0
	for _, s := range sizes {
		total += s
	}
	if total != 101 || len(sizes) > 3 {
		t.Fatalf("expected 101 acked in <=3 batched requests (sizes=%v), got total=%d", sizes, total)
	}
}

func TestConsumeFixedBatchAndLargeConcurrency(t *testing.T) {
	var maxReqLimit atomic.Int64
	var produced atomic.Int64
	var seen atomic.Int64
	const total = 600
	q, closeSrv := newTestQueueClient(t, func(w http.ResponseWriter, r *http.Request) {
		raw, _ := io.ReadAll(r.Body)
		switch r.URL.Path {
		case "/databases/main/queues/jobs/receive":
			var req struct {
				Limit int `json:"limit"`
			}
			_ = json.Unmarshal(raw, &req)
			for {
				prev := maxReqLimit.Load()
				if int64(req.Limit) <= prev || maxReqLimit.CompareAndSwap(prev, int64(req.Limit)) {
					break
				}
			}
			rem := total - produced.Load()
			if rem <= 0 {
				<-r.Context().Done()
				return
			}
			take := int(min(int64(req.Limit), rem))
			start := produced.Add(int64(take)) - int64(take)
			var sb strings.Builder
			sb.WriteString(`{"messages":[`)
			for i := range take {
				if i > 0 {
					sb.WriteByte(',')
				}
				id := strconv.FormatInt(start+int64(i), 10)
				sb.WriteString(`{"id":"f` + id + `","body":{},"attempt":1,"enqueuedAt":"2026-01-01T00:00:00Z","lease":"lf` + id + `","expiresAt":"2026-01-01T00:00:30Z"}`)
			}
			sb.WriteString(`]}`)
			writeJSON(w, 200, sb.String())
		case "/databases/main/queues/jobs/ack/batch":
			var req struct {
				Messages []AckMessage `json:"messages"`
			}
			_ = json.Unmarshal(raw, &req)
			writeJSON(w, 200, `{"acknowledged":`+strconv.Itoa(len(req.Messages))+`,"lost":[]}`)
		}
	})
	defer closeSrv()

	ctx, cancel := context.WithCancel(t.Context())
	err := q.Consume(ctx, func(context.Context, *QueueDelivery) error {
		if seen.Add(1) >= total {
			cancel()
		}
		return nil
	}, &ConsumeOptions{
		Batch:               10,
		Concurrency:         250,
		Wait:                time.Second,
		DisableLeaseRenewal: true,
	})
	if err != nil {
		t.Fatal(err)
	}
	if maxReqLimit.Load() > 10 {
		t.Fatalf("fixed Batch=10 exceeded: maxReqLimit=%d", maxReqLimit.Load())
	}
	if seen.Load() != total {
		t.Fatalf("expected %d processed, got %d", total, seen.Load())
	}
}
