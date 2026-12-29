package main

import (
	"context"
	"fmt"
	"slices"
	"sync"
	"sync/atomic"
	"time"

	ts "github.com/TerraScale/terrascale/sdk/go"
)

type queueHandles struct {
	name  string
	plain *plainQueueClient
	q     *ts.NativeQueue
}

func makeQueueHandles(env *queueBenchEnv, db *ts.Database, scenario string, size int) queueHandles {
	name := fmt.Sprintf("qb-%s-%d-%d-%d", env.label, env.run, size, time.Now().UnixNano()%1_000_000_000)
	if len(name) > 90 {
		name = name[:90]
	}
	return queueHandles{
		name:  name,
		plain: newPlainQueueClient(env, name),
		q:     db.Queue(name),
	}
}

func cleanupQueue(h queueHandles) {
	ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
	defer cancel()
	_, _ = h.q.Delete(ctx, true)
}

func prefillQueue(ctx context.Context, h queueHandles, count int, tag, pad string) error {
	for start := 0; start < count; start += 100 {
		n := min(100, count-start)
		msgs := make([]queuePayload, n)
		for i := range n {
			msgs[i] = queuePayload{Seq: fmt.Sprintf("%08d", start+i), Tag: tag, Pad: pad}
		}
		if err := h.plain.sendBatch(ctx, msgs); err != nil {
			return err
		}
	}
	return nil
}

func drainCountFor(env *queueBenchEnv, scenario string, size int) int {
	base := int(env.secs * 400)
	switch scenario {
	case "recv_ack_1":
		base = int(env.secs * 250)
	case "recv_ack_64":
		base = int(env.secs * 1500)
	case "consume_1":
		base = int(env.secs * 300)
	case "consume_16":
		base = int(env.secs * 1500)
	case "consume_64":
		base = int(env.secs * 2500)
	}
	if size >= 4096 {
		base = max(100, base*2/3)
	}
	return max(100, min(base, 8000))
}

func finishStats(samples []float64) (p50, p95, p99 *float64) {
	if len(samples) == 0 {
		return nil, nil, nil
	}
	sorted := slices.Clone(samples)
	slices.Sort(sorted)
	return ptr(roundTo(percentile(sorted, 50), 4)),
		ptr(roundTo(percentile(sorted, 95), 4)),
		ptr(roundTo(percentile(sorted, 99), 4))
}

func runQueueScenario(env *queueBenchEnv, db *ts.Database, scenario string, size int) queueBenchResult {
	res := queueBenchResult{
		SDK:          "go",
		Variant:      env.label,
		Run:          env.run,
		Scenario:     scenario,
		PayloadBytes: size,
	}
	h := makeQueueHandles(env, db, scenario, size)
	defer cleanupQueue(h)
	tag := fmt.Sprintf("r%d-%d", env.run, size)
	pad := makePad(tag, size)
	ctx := context.Background()
	usePlain := env.variant == "plain"

	var (
		msgs    int64
		totalMs float64
		samples []float64
		acked   int64
		ok      bool
		err     error
		snap0   cpuAllocSnap
		snap1   cpuAllocSnap
	)

	switch scenario {
	case "send_1":
		msgs, totalMs, samples, acked, ok, snap0, snap1, err = benchSend(ctx, env, h, usePlain, 1, tag, pad)
	case "send_64":
		msgs, totalMs, samples, acked, ok, snap0, snap1, err = benchSend(ctx, env, h, usePlain, 64, tag, pad)
	case "send_batch_100":
		msgs, totalMs, samples, acked, ok, snap0, snap1, err = benchSendBatch(ctx, env, h, usePlain, 100, tag, pad)
	case "recv_ack_1":
		msgs, totalMs, samples, acked, ok, snap0, snap1, err = benchRecvAck(ctx, env, h, usePlain, 1, drainCountFor(env, scenario, size), tag, pad)
	case "recv_ack_64":
		msgs, totalMs, samples, acked, ok, snap0, snap1, err = benchRecvAck(ctx, env, h, usePlain, 64, drainCountFor(env, scenario, size), tag, pad)
	case "consume_1":
		msgs, totalMs, samples, acked, ok, snap0, snap1, err = benchConsume(ctx, env, h, usePlain, 1, drainCountFor(env, scenario, size), tag, pad)
	case "consume_16":
		msgs, totalMs, samples, acked, ok, snap0, snap1, err = benchConsume(ctx, env, h, usePlain, 16, drainCountFor(env, scenario, size), tag, pad)
	case "consume_64":
		msgs, totalMs, samples, acked, ok, snap0, snap1, err = benchConsume(ctx, env, h, usePlain, 64, drainCountFor(env, scenario, size), tag, pad)
	case "wakeup":
		msgs, totalMs, samples, acked, ok, snap0, snap1, err = benchWakeup(ctx, env, h, usePlain, tag, pad)
	default:
		err = fmt.Errorf("unknown scenario %q", scenario)
	}

	if err != nil {
		res.Error = err.Error()
		return res
	}
	res.Messages = msgs
	res.TotalMs = roundTo(totalMs, 3)
	if totalMs > 0 {
		res.MsgsPerSec = roundTo(float64(msgs)/(totalMs/1000), 1)
	}
	res.P50Ms, res.P95Ms, res.P99Ms = finishStats(samples)
	res.CpuMs, res.CpuUsPerMsg, res.AllocsPerMsg, res.AllocBytesPerMsg = diffSnap(snap0, snap1, msgs)
	res.Verified = ok
	res.Acknowledged = acked
	return res
}

func benchSend(ctx context.Context, env *queueBenchEnv, h queueHandles, usePlain bool, callers int, tag, pad string) (int64, float64, []float64, int64, bool, cpuAllocSnap, cpuAllocSnap, error) {
	warm := queuePayload{Seq: "00000000", Tag: tag, Pad: pad}
	for range min(callers, 8) {
		if usePlain {
			if err := h.plain.send(ctx, warm); err != nil {
				return 0, 0, nil, 0, false, cpuAllocSnap{}, cpuAllocSnap{}, err
			}
		} else {
			if _, err := h.q.Send(ctx, warm, nil); err != nil {
				return 0, 0, nil, 0, false, cpuAllocSnap{}, cpuAllocSnap{}, err
			}
		}
	}
	deadline := time.Now().Add(time.Duration(env.secs * float64(time.Second)))
	var seq atomic.Int64
	var mu sync.Mutex
	var samples []float64
	var firstErr atomic.Value
	var wg sync.WaitGroup
	snap0 := takeSnap()
	tStart := now()
	for range callers {
		wg.Add(1)
		go func() {
			defer wg.Done()
			local := make([]float64, 0, 256)
			for time.Now().Before(deadline) && firstErr.Load() == nil {
				n := seq.Add(1)
				p := queuePayload{Seq: fmt.Sprintf("%08d", n), Tag: tag, Pad: pad}
				t0 := now()
				var err error
				if usePlain {
					err = h.plain.send(ctx, p)
				} else {
					_, err = h.q.Send(ctx, p, nil)
				}
				if err != nil {
					firstErr.Store(err)
					return
				}
				local = append(local, now()-t0)
			}
			mu.Lock()
			samples = append(samples, local...)
			mu.Unlock()
		}()
	}
	wg.Wait()
	totalMs := now() - tStart
	snap1 := takeSnap()
	if v := firstErr.Load(); v != nil {
		return 0, 0, nil, 0, false, snap0, snap1, v.(error)
	}
	sent := seq.Load()
	checkCount := min(int(sent), 200)
	verified := true
	for checked := 0; checked < checkCount; {
		ds, err := h.plain.receive(ctx, min(50, checkCount-checked), 0)
		if err != nil || len(ds) == 0 {
			verified = false
			break
		}
		items := make([]plainAckItem, len(ds))
		for i, d := range ds {
			if _, err := verifyPayload(d.Body, tag, pad); err != nil {
				return 0, 0, nil, 0, false, snap0, snap1, err
			}
			items[i] = plainAckItem{ID: d.ID, Lease: d.Lease}
		}
		if _, err := h.plain.ackBatch(ctx, items); err != nil {
			return 0, 0, nil, 0, false, snap0, snap1, err
		}
		checked += len(ds)
	}
	return sent, totalMs, samples, int64(checkCount), verified, snap0, snap1, nil
}

func benchSendBatch(ctx context.Context, env *queueBenchEnv, h queueHandles, usePlain bool, batchSize int, tag, pad string) (int64, float64, []float64, int64, bool, cpuAllocSnap, cpuAllocSnap, error) {
	warm := make([]queuePayload, batchSize)
	for i := range batchSize {
		warm[i] = queuePayload{Seq: fmt.Sprintf("%08d", i), Tag: tag, Pad: pad}
	}
	if usePlain {
		if err := h.plain.sendBatch(ctx, warm); err != nil {
			return 0, 0, nil, 0, false, cpuAllocSnap{}, cpuAllocSnap{}, err
		}
	} else {
		msgs := make([]ts.QueueMessage, batchSize)
		for i := range batchSize {
			msgs[i] = ts.QueueMessage{Body: warm[i]}
		}
		if _, err := h.q.SendBatch(ctx, msgs); err != nil {
			return 0, 0, nil, 0, false, cpuAllocSnap{}, cpuAllocSnap{}, err
		}
	}
	deadline := time.Now().Add(time.Duration(env.secs * float64(time.Second)))
	var seq int64
	samples := make([]float64, 0, 256)
	payloads := make([]queuePayload, batchSize)
	sdkMsgs := make([]ts.QueueMessage, batchSize)
	snap0 := takeSnap()
	tStart := now()
	for time.Now().Before(deadline) {
		for i := range batchSize {
			seq++
			payloads[i] = queuePayload{Seq: fmt.Sprintf("%08d", seq), Tag: tag, Pad: pad}
			sdkMsgs[i] = ts.QueueMessage{Body: payloads[i]}
		}
		t0 := now()
		var err error
		if usePlain {
			err = h.plain.sendBatch(ctx, payloads)
		} else {
			var receipts []ts.SentMessage
			receipts, err = h.q.SendBatch(ctx, sdkMsgs)
			if err == nil && len(receipts) != batchSize {
				err = fmt.Errorf("SendBatch returned %d receipts, want %d", len(receipts), batchSize)
			}
		}
		if err != nil {
			return 0, 0, nil, 0, false, snap0, takeSnap(), err
		}
		samples = append(samples, now()-t0)
	}
	totalMs := now() - tStart
	snap1 := takeSnap()
	ds, err := h.plain.receive(ctx, batchSize, 0)
	if err != nil {
		return 0, 0, nil, 0, false, snap0, snap1, err
	}
	items := make([]plainAckItem, len(ds))
	for i, d := range ds {
		if _, err := verifyPayload(d.Body, tag, pad); err != nil {
			return 0, 0, nil, 0, false, snap0, snap1, err
		}
		items[i] = plainAckItem{ID: d.ID, Lease: d.Lease}
	}
	if len(items) > 0 {
		if _, err := h.plain.ackBatch(ctx, items); err != nil {
			return 0, 0, nil, 0, false, snap0, snap1, err
		}
	}
	return seq, totalMs, samples, int64(len(ds)), len(ds) == batchSize, snap0, snap1, nil
}

func benchRecvAck(ctx context.Context, env *queueBenchEnv, h queueHandles, usePlain bool, callers, total int, tag, pad string) (int64, float64, []float64, int64, bool, cpuAllocSnap, cpuAllocSnap, error) {
	if err := prefillQueue(ctx, h, total, tag, pad); err != nil {
		return 0, 0, nil, 0, false, cpuAllocSnap{}, cpuAllocSnap{}, err
	}
	seen := make([]atomic.Bool, total)
	var received, acked atomic.Int64
	var mu sync.Mutex
	var samples []float64
	var firstErr atomic.Value
	var wg sync.WaitGroup
	limit := 1
	snap0 := takeSnap()
	tStart := now()
	for range callers {
		wg.Add(1)
		go func() {
			defer wg.Done()
			local := make([]float64, 0, max(16, total/callers))
			for firstErr.Load() == nil && received.Load() < int64(total) {
				t0 := now()
				var id, lease string
				var body queuePayload
				if usePlain {
					ds, err := h.plain.receive(ctx, 1, 0)
					if err != nil {
						firstErr.Store(err)
						return
					}
					if len(ds) == 0 {
						break
					}
					id, lease, body = ds[0].ID, ds[0].Lease, ds[0].Body
					if err := h.plain.ack(ctx, id, lease); err != nil {
						firstErr.Store(err)
						return
					}
				} else {
					ds, err := h.q.Receive(ctx, &ts.ReceiveOptions{Limit: &limit})
					if err != nil {
						firstErr.Store(err)
						return
					}
					if len(ds) == 0 {
						break
					}
					id, lease = ds[0].ID, ds[0].Lease
					if err := ds[0].Decode(&body); err != nil {
						firstErr.Store(err)
						return
					}
					if _, err := h.q.Ack(ctx, id, lease); err != nil {
						firstErr.Store(err)
						return
					}
				}
				local = append(local, now()-t0)
				idx, err := verifyPayload(body, tag, pad)
				if err != nil || idx >= total || seen[idx].Swap(true) {
					if err == nil {
						err = fmt.Errorf("duplicate or out-of-range seq %d", idx)
					}
					firstErr.Store(err)
					return
				}
				received.Add(1)
				acked.Add(1)
			}
			mu.Lock()
			samples = append(samples, local...)
			mu.Unlock()
		}()
	}
	wg.Wait()
	totalMs := now() - tStart
	snap1 := takeSnap()
	if v := firstErr.Load(); v != nil {
		return 0, 0, nil, 0, false, snap0, snap1, v.(error)
	}
	st, err := h.plain.stats(ctx)
	if err != nil {
		return 0, 0, nil, 0, false, snap0, snap1, err
	}
	verified := received.Load() == int64(total) && acked.Load() == int64(total) && st.Ready == 0 && st.InFlight == 0 && st.Dead == 0 && st.Acknowledged == int64(total)
	return received.Load(), totalMs, samples, st.Acknowledged, verified, snap0, snap1, nil
}

func benchConsume(ctx context.Context, env *queueBenchEnv, h queueHandles, usePlain bool, concurrency, total int, tag, pad string) (int64, float64, []float64, int64, bool, cpuAllocSnap, cpuAllocSnap, error) {
	if err := prefillQueue(ctx, h, total, tag, pad); err != nil {
		return 0, 0, nil, 0, false, cpuAllocSnap{}, cpuAllocSnap{}, err
	}
	batch := min(max(10, concurrency), 100)
	seen := make([]atomic.Bool, total)
	var handled atomic.Int64
	var firstErr atomic.Value
	runCtx, cancel := context.WithCancel(ctx)
	defer cancel()
	snap0 := takeSnap()
	tStart := now()
	if usePlain {
		if err := runPlainConsume(runCtx, cancel, h.plain, batch, concurrency, total, tag, pad, seen, &handled, &firstErr); err != nil {
			return 0, 0, nil, 0, false, snap0, takeSnap(), err
		}
	} else {
		err := h.q.Consume(runCtx, func(ctx context.Context, d *ts.QueueDelivery) error {
			var body queuePayload
			if err := d.Decode(&body); err != nil {
				firstErr.Store(err)
				cancel()
				return err
			}
			idx, err := verifyPayload(body, tag, pad)
			if err != nil || idx >= total || seen[idx].Swap(true) {
				if err == nil {
					err = fmt.Errorf("duplicate or out-of-range seq %d", idx)
				}
				firstErr.Store(err)
				cancel()
				return err
			}
			if handled.Add(1) >= int64(total) {
				cancel()
			}
			return nil
		}, &ts.ConsumeOptions{
			Batch:       batch,
			Concurrency: concurrency,
			Wait:        5 * time.Second,
			OnError: func(err error) {
				if runCtx.Err() == nil {
					firstErr.CompareAndSwap(nil, err)
				}
			},
		})
		if err != nil && runCtx.Err() == nil {
			return 0, 0, nil, 0, false, snap0, takeSnap(), err
		}
	}
	totalMs := now() - tStart
	snap1 := takeSnap()
	if v := firstErr.Load(); v != nil {
		return 0, 0, nil, 0, false, snap0, snap1, v.(error)
	}
	st, err := h.plain.stats(ctx)
	if err != nil {
		return 0, 0, nil, 0, false, snap0, snap1, err
	}
	verified := handled.Load() == int64(total) && st.Ready == 0 && st.InFlight == 0 && st.Dead == 0 && st.Acknowledged == int64(total)
	return handled.Load(), totalMs, nil, st.Acknowledged, verified, snap0, snap1, nil
}

func runPlainConsume(ctx context.Context, cancel context.CancelFunc, c *plainQueueClient, batch, concurrency, total int, tag, pad string, seen []atomic.Bool, handled *atomic.Int64, firstErr *atomic.Value) error {
	jobs := make(chan plainDelivery, concurrency+batch)
	acks := make(chan plainAckItem, concurrency+batch)
	var workers sync.WaitGroup
	var ackWG sync.WaitGroup
	ackWG.Add(1)
	go func() {
		defer ackWG.Done()
		buf := make([]plainAckItem, 0, 250)
		flush := func() {
			if len(buf) == 0 {
				return
			}
			fctx, done := context.WithTimeout(context.Background(), 30*time.Second)
			res, err := c.ackBatch(fctx, buf)
			done()
			if err != nil {
				firstErr.CompareAndSwap(nil, err)
			} else if len(res.Lost) > 0 {
				firstErr.CompareAndSwap(nil, fmt.Errorf("plain ack batch lost %d", len(res.Lost)))
			}
			buf = buf[:0]
		}
		for item := range acks {
			buf = append(buf, item)
			drain := true
			for drain && len(buf) < 250 {
				select {
				case next, ok := <-acks:
					if !ok {
						flush()
						return
					}
					buf = append(buf, next)
				default:
					drain = false
				}
			}
			if len(buf) >= 250 || (concurrency == 1 && len(buf) >= 1) {
				flush()
				continue
			}
			timer := time.NewTimer(time.Millisecond)
			waiting := true
			for waiting && len(buf) < 250 {
				select {
				case next, ok := <-acks:
					if !ok {
						timer.Stop()
						flush()
						return
					}
					buf = append(buf, next)
				case <-timer.C:
					waiting = false
				}
			}
			timer.Stop()
			flush()
		}
		flush()
	}()
	for range concurrency {
		workers.Add(1)
		go func() {
			defer workers.Done()
			for d := range jobs {
				idx, err := verifyPayload(d.Body, tag, pad)
				if err != nil || idx >= total || seen[idx].Swap(true) {
					if err == nil {
						err = fmt.Errorf("duplicate or out-of-range seq %d", idx)
					}
					firstErr.CompareAndSwap(nil, err)
					cancel()
					continue
				}
				acks <- plainAckItem{ID: d.ID, Lease: d.Lease}
				if handled.Add(1) >= int64(total) {
					cancel()
				}
			}
		}()
	}
	for ctx.Err() == nil {
		ds, err := c.receive(ctx, batch, 5000)
		if err != nil {
			if ctx.Err() != nil {
				break
			}
			firstErr.CompareAndSwap(nil, err)
			cancel()
			break
		}
		for _, d := range ds {
			select {
			case jobs <- d:
			case <-ctx.Done():
			}
		}
	}
	close(jobs)
	workers.Wait()
	close(acks)
	ackWG.Wait()
	return nil
}

func benchWakeup(ctx context.Context, env *queueBenchEnv, h queueHandles, usePlain bool, tag, pad string) (int64, float64, []float64, int64, bool, cpuAllocSnap, cpuAllocSnap, error) {
	iters := max(40, min(150, int(env.secs*40)))
	samples := make([]float64, 0, iters)
	got := make(chan queuePayload, 4)
	sentAt := make([]atomic.Int64, iters)
	runCtx, cancel := context.WithCancel(ctx)
	defer cancel()
	var consumerErr atomic.Value
	var recvDone sync.WaitGroup
	var handled atomic.Int64
	snap0 := takeSnap()
	tStart := now()
	recvDone.Add(1)
	if usePlain {
		go func() {
			defer recvDone.Done()
			for runCtx.Err() == nil {
				ds, err := h.plain.receive(runCtx, 1, 10000)
				if err != nil {
					if runCtx.Err() == nil {
						consumerErr.Store(err)
					}
					return
				}
				for _, d := range ds {
					got <- d.Body
					if err := h.plain.ack(context.Background(), d.ID, d.Lease); err != nil {
						consumerErr.Store(err)
						return
					}
					if handled.Add(1) >= int64(iters) {
						return
					}
				}
			}
		}()
	} else {
		go func() {
			defer recvDone.Done()
			err := h.q.Consume(runCtx, func(ctx context.Context, d *ts.QueueDelivery) error {
				var body queuePayload
				if err := d.Decode(&body); err != nil {
					consumerErr.Store(err)
					return err
				}
				got <- body
				if handled.Add(1) >= int64(iters) {
					cancel()
				}
				return nil
			}, &ts.ConsumeOptions{
				Batch:       1,
				Concurrency: 1,
				Wait:        10 * time.Second,
				OnError: func(err error) {
					if runCtx.Err() == nil {
						consumerErr.CompareAndSwap(nil, err)
					}
				},
			})
			if err != nil && runCtx.Err() == nil {
				consumerErr.Store(err)
			}
		}()
	}
	time.Sleep(15 * time.Millisecond)
	for i := range iters {
		p := queuePayload{Seq: fmt.Sprintf("%08d", i), Tag: tag, Pad: pad}
		t0 := time.Now()
		sentAt[i].Store(t0.UnixNano())
		if usePlain {
			if err := h.plain.send(ctx, p); err != nil {
				cancel()
				recvDone.Wait()
				return 0, 0, nil, 0, false, snap0, takeSnap(), err
			}
		} else {
			if _, err := h.q.Send(ctx, p, nil); err != nil {
				cancel()
				recvDone.Wait()
				return 0, 0, nil, 0, false, snap0, takeSnap(), err
			}
		}
		select {
		case body := <-got:
			lat := float64(time.Since(t0).Nanoseconds()) / 1e6
			idx, err := verifyPayload(body, tag, pad)
			if err != nil || idx != i {
				cancel()
				recvDone.Wait()
				if err == nil {
					err = fmt.Errorf("wakeup seq mismatch: got %d want %d", idx, i)
				}
				return 0, 0, nil, 0, false, snap0, takeSnap(), err
			}
			samples = append(samples, lat)
		case <-time.After(10 * time.Second):
			cancel()
			recvDone.Wait()
			return 0, 0, nil, 0, false, snap0, takeSnap(), fmt.Errorf("wakeup timeout on iter %d", i)
		}
	}
	cancel()
	recvDone.Wait()
	totalMs := now() - tStart
	snap1 := takeSnap()
	if v := consumerErr.Load(); v != nil {
		return 0, 0, nil, 0, false, snap0, snap1, v.(error)
	}
	st, err := h.plain.stats(ctx)
	if err != nil {
		return 0, 0, nil, 0, false, snap0, snap1, err
	}
	verified := len(samples) == iters && st.Ready == 0 && st.InFlight == 0 && st.Dead == 0 && st.Acknowledged == int64(iters)
	return int64(iters), totalMs, samples, st.Acknowledged, verified, snap0, snap1, nil
}
