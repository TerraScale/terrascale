package main

import (
	"bytes"
	"context"
	"encoding/json"
	"fmt"
	"sync"
	"sync/atomic"
	"time"
)

func runCmpRecvAckC64(ctx context.Context, client *tsClient, cfg BenchConfig, pf *PayloadFactory, durability string, _ int) ScenarioResult {
	workers, warmup, count := 64, 256, 2000
	total := warmup + count
	res := ScenarioResult{
		Scenario:     "recv-ack-c64",
		Durability:   durability,
		Concurrency:  workers,
		BatchSize:    1,
		WarmupMsgs:   warmup,
		Messages:     count,
		Operations:   count,
		PayloadBytes: pf.SampleBytes(),
	}
	queue := fmt.Sprintf("cmp_%s_ra64", cfg.RunID)
	if _, err := prefillQueue(ctx, client, pf, queue, total, 100, 8); err != nil {
		res.Error = err.Error()
		return res
	}
	seen := make([]atomic.Int32, total+1)
	samples := make([]int64, count)
	phases := make([]cyclePhases, count)
	var claimed atomic.Int64
	var startedNs atomic.Int64
	var firstErr firstFailure
	var wg sync.WaitGroup
	for w := 0; w < workers; w++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			for {
				if firstErr.Load() != nil {
					return
				}
				slot := claimed.Add(1)
				if slot > int64(total) {
					return
				}
				if slot == int64(warmup+1) {
					startedNs.CompareAndSwap(0, time.Now().UnixNano())
				}
				t0 := time.Now()
				rec, err := client.receiveWithWait(ctx, queue, 1, 5000)
				t1 := time.Now()
				if err != nil || len(rec.Messages) != 1 {
					firstErr.Store(fmt.Errorf("recv slot=%d err=%v len=%d", slot, err, len(rec.Messages)))
					return
				}
				msg := rec.Messages[0]
				var p BenchPayload
				if err := json.Unmarshal(msg.Body, &p); err != nil || p.Seq == 0 || p.Seq > uint64(total) {
					firstErr.Store(fmt.Errorf("bad payload slot=%d seq=%d err=%v", slot, p.Seq, err))
					return
				}
				if msg.Attempt != 1 || !bytes.Equal(msg.Body, pf.BuildBytes(p.Seq)) {
					firstErr.Store(fmt.Errorf("verify fail seq=%d attempt=%d", p.Seq, msg.Attempt))
					return
				}
				if seen[p.Seq].Add(1) != 1 {
					firstErr.Store(fmt.Errorf("dup seq=%d", p.Seq))
					return
				}
				t2 := time.Now()
				if err := client.ack(ctx, queue, msg.ID, msg.Lease); err != nil {
					firstErr.Store(fmt.Errorf("ack fail seq=%d err=%v", p.Seq, err))
					return
				}
				t3 := time.Now()
				if slot > int64(warmup) {
					idx := int(slot) - warmup - 1
					samples[idx] = t3.Sub(t0).Nanoseconds()
					phases[idx] = cyclePhases{t1.Sub(t0), t2.Sub(t1), t3.Sub(t2)}
				}
			}
		}()
	}
	wg.Wait()
	elapsed := time.Duration(time.Now().UnixNano() - startedNs.Load())
	if err := firstErr.Load(); err != nil {
		res.Error = err.Error()
		return res
	}
	res.PhasesMs = phaseStats([3]string{"receive", "verify", "ack"}, phases)
	after, err := client.getQueueStats(ctx, queue)
	if err != nil {
		res.VerifyDetail = err.Error()
	} else if after.Ready != 0 || after.InFlight != 0 || after.Acknowledged != int64(total) {
		res.VerifyDetail = fmt.Sprintf("post mismatch ready=%d inFlight=%d acked=%d want=%d", after.Ready, after.InFlight, after.Acknowledged, total)
	} else {
		res.Verified = true
		res.VerifyDetail = fmt.Sprintf("verified=%d acked=%d", total, after.Acknowledged)
	}
	return FinalizeResult(res, samples, elapsed)
}

func runCmpSendRecvAck(ctx context.Context, client *tsClient, cfg BenchConfig, pf *PayloadFactory, durability string, _ int) ScenarioResult {
	warmup, count := 100, 1000
	res := ScenarioResult{
		Scenario:     "send-recv-ack",
		Durability:   durability,
		Concurrency:  1,
		BatchSize:    1,
		WarmupMsgs:   warmup,
		Messages:     count,
		Operations:   count,
		PayloadBytes: pf.SampleBytes(),
	}
	queue := fmt.Sprintf("cmp_%s_e2e", cfg.RunID)
	cycle := func(seq uint64) (cyclePhases, error) {
		payload := pf.BuildBytes(seq)
		t0 := time.Now()
		sr, err := client.sendOne(ctx, queue, payload)
		t1 := time.Now()
		if err != nil || sr.ID == "" {
			return cyclePhases{}, fmt.Errorf("send %d err=%v", seq, err)
		}
		rr, err := client.receiveWithWait(ctx, queue, 1, 5000)
		t2 := time.Now()
		if err != nil || len(rr.Messages) != 1 {
			return cyclePhases{}, fmt.Errorf("recv %d err=%v len=%d", seq, err, len(rr.Messages))
		}
		msg := rr.Messages[0]
		if msg.ID != sr.ID || msg.Attempt != 1 || !bytes.Equal(msg.Body, payload) {
			return cyclePhases{}, fmt.Errorf("verify %d idMatch=%v attempt=%d", seq, msg.ID == sr.ID, msg.Attempt)
		}
		if err := client.ack(ctx, queue, msg.ID, msg.Lease); err != nil {
			return cyclePhases{}, fmt.Errorf("ack %d err=%v", seq, err)
		}
		return cyclePhases{t1.Sub(t0), t2.Sub(t1), time.Since(t2)}, nil
	}
	for i := 0; i < warmup; i++ {
		if _, err := cycle(uint64(i + 1)); err != nil {
			res.Error = err.Error()
			return res
		}
	}
	samples := make([]int64, count)
	phases := make([]cyclePhases, count)
	start := time.Now()
	for i := 0; i < count; i++ {
		t0 := time.Now()
		p, err := cycle(uint64(warmup + i + 1))
		if err != nil {
			res.Error = err.Error()
			return res
		}
		samples[i] = time.Since(t0).Nanoseconds()
		phases[i] = p
	}
	elapsed := time.Since(start)
	res.PhasesMs = phaseStats([3]string{"send", "receive", "ack"}, phases)
	after, err := client.getQueueStats(ctx, queue)
	if err != nil {
		res.VerifyDetail = err.Error()
	} else if after.Ready != 0 || after.InFlight != 0 || after.Acknowledged != int64(warmup+count) {
		res.VerifyDetail = fmt.Sprintf("post mismatch ready=%d inFlight=%d acked=%d", after.Ready, after.InFlight, after.Acknowledged)
	} else {
		res.Verified = true
		res.VerifyDetail = fmt.Sprintf("verified=%d acked=%d", warmup+count, after.Acknowledged)
	}
	return FinalizeResult(res, samples, elapsed)
}

func runCmpWakeupLatency(ctx context.Context, client *tsClient, cfg BenchConfig, pf *PayloadFactory, durability string, _ int) ScenarioResult {
	warmup, count := 50, 300
	res := ScenarioResult{
		Scenario:     "wakeup-latency",
		Durability:   durability,
		Concurrency:  1,
		BatchSize:    1,
		WarmupMsgs:   warmup,
		Messages:     count,
		Operations:   count,
		PayloadBytes: pf.SampleBytes(),
	}
	queue := fmt.Sprintf("cmp_%s_wake", cfg.RunID)
	step := func(seq uint64) (int64, cyclePhases, error) {
		payload := pf.BuildBytes(seq)
		type recvOut struct {
			resp tsReceiveResponse
			err  error
			at   time.Time
		}
		ch := make(chan recvOut, 1)
		go func() {
			r, err := client.receiveWithWait(ctx, queue, 1, 5000)
			ch <- recvOut{resp: r, err: err, at: time.Now()}
		}()
		time.Sleep(15 * time.Millisecond)
		tSend := time.Now()
		sr, err := client.sendOne(ctx, queue, payload)
		tSent := time.Now()
		if err != nil || sr.ID == "" {
			return 0, cyclePhases{}, fmt.Errorf("send %d err=%v", seq, err)
		}
		got := <-ch
		if got.err != nil || len(got.resp.Messages) != 1 {
			return 0, cyclePhases{}, fmt.Errorf("recv %d err=%v len=%d", seq, got.err, len(got.resp.Messages))
		}
		msg := got.resp.Messages[0]
		if msg.ID != sr.ID || msg.Attempt != 1 || !bytes.Equal(msg.Body, payload) {
			return 0, cyclePhases{}, fmt.Errorf("verify %d mismatch", seq)
		}
		tAck0 := time.Now()
		if err := client.ack(ctx, queue, msg.ID, msg.Lease); err != nil {
			return 0, cyclePhases{}, fmt.Errorf("ack %d err=%v", seq, err)
		}
		wake := got.at.Sub(tSend)
		afterSend := got.at.Sub(tSent)
		if afterSend < 0 {
			afterSend = 0
		}
		return wake.Nanoseconds(), cyclePhases{tSent.Sub(tSend), afterSend, time.Since(tAck0)}, nil
	}
	for i := 0; i < warmup; i++ {
		if _, _, err := step(uint64(i + 1)); err != nil {
			res.Error = err.Error()
			return res
		}
	}
	samples := make([]int64, count)
	phases := make([]cyclePhases, count)
	start := time.Now()
	for i := 0; i < count; i++ {
		ns, p, err := step(uint64(warmup + i + 1))
		if err != nil {
			res.Error = err.Error()
			return res
		}
		samples[i] = ns
		phases[i] = p
	}
	elapsed := time.Since(start)
	res.PhasesMs = phaseStats([3]string{"send", "recv_after_send", "ack"}, phases)
	after, err := client.getQueueStats(ctx, queue)
	if err != nil {
		res.VerifyDetail = err.Error()
	} else if after.Ready != 0 || after.InFlight != 0 || after.Acknowledged != int64(warmup+count) {
		res.VerifyDetail = fmt.Sprintf("post mismatch ready=%d inFlight=%d acked=%d", after.Ready, after.InFlight, after.Acknowledged)
	} else {
		res.Verified = true
		res.VerifyDetail = fmt.Sprintf("verified=%d acked=%d", warmup+count, after.Acknowledged)
	}
	return FinalizeResult(res, samples, elapsed)
}

func runCmpDrain(ctx context.Context, client *tsClient, cfg BenchConfig, pf *PayloadFactory, durability string, total int) ScenarioResult {
	workers := 64
	res := ScenarioResult{
		Scenario:     "drain-100k",
		Durability:   durability,
		Concurrency:  workers,
		BatchSize:    100,
		WarmupMsgs:   0,
		Messages:     total,
		Operations:   total,
		PayloadBytes: pf.SampleBytes(),
	}
	queue := fmt.Sprintf("cmp_%s_drain", cfg.RunID)
	prefillElapsed, err := prefillQueue(ctx, client, pf, queue, total, 100, 8)
	if err != nil {
		res.Error = err.Error()
		return res
	}
	stats, err := client.getQueueStats(ctx, queue)
	if err != nil {
		res.Error = err.Error()
		return res
	}
	if stats.Enqueued != int64(total) || stats.Ready != int64(total) {
		res.Error = fmt.Sprintf("prefill mismatch enqueued=%d ready=%d want=%d", stats.Enqueued, stats.Ready, total)
		return res
	}

	seen := make([]atomic.Int32, total+1)
	var received atomic.Int64
	var acked atomic.Int64
	var firstErr firstFailure
	var wg sync.WaitGroup
	batchSamples := make(chan int64, (total/100)+workers*4)
	start := time.Now()
	for w := 0; w < workers; w++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			for {
				if firstErr.Load() != nil {
					return
				}
				if received.Load() >= int64(total) {
					return
				}
				t0 := time.Now()
				rec, err := client.receiveWithWait(ctx, queue, 100, 1000)
				if err != nil {
					firstErr.Store(err)
					return
				}
				if len(rec.Messages) == 0 {
					if received.Load() >= int64(total) {
						return
					}
					continue
				}
				for _, msg := range rec.Messages {
					var p BenchPayload
					if err := json.Unmarshal(msg.Body, &p); err != nil || p.Seq == 0 || p.Seq > uint64(total) {
						firstErr.Store(fmt.Errorf("bad payload seq=%d err=%v", p.Seq, err))
						return
					}
					if msg.Attempt != 1 || !bytes.Equal(msg.Body, pf.BuildBytes(p.Seq)) {
						firstErr.Store(fmt.Errorf("verify fail seq=%d attempt=%d", p.Seq, msg.Attempt))
						return
					}
					if seen[p.Seq].Add(1) != 1 {
						firstErr.Store(fmt.Errorf("dup seq=%d", p.Seq))
						return
					}
					received.Add(1)
					if err := client.ack(ctx, queue, msg.ID, msg.Lease); err != nil {
						firstErr.Store(fmt.Errorf("ack fail seq=%d err=%v", p.Seq, err))
						return
					}
					acked.Add(1)
				}
				select {
				case batchSamples <- time.Since(t0).Nanoseconds():
				default:
				}
			}
		}()
	}
	wg.Wait()
	elapsed := time.Since(start)
	close(batchSamples)
	var samples []int64
	for v := range batchSamples {
		samples = append(samples, v)
	}
	if err := firstErr.Load(); err != nil {
		res.Error = err.Error()
		return res
	}
	after, err := client.getQueueStats(ctx, queue)
	if err != nil {
		res.VerifyDetail = err.Error()
	} else if after.Ready != 0 || after.InFlight != 0 || after.Acknowledged != int64(total) {
		res.VerifyDetail = fmt.Sprintf("post mismatch ready=%d inFlight=%d acked=%d want=%d", after.Ready, after.InFlight, after.Acknowledged, total)
	} else {
		res.Verified = true
		res.VerifyDetail = fmt.Sprintf("verified=%d acked=%d prefillMs=%.1f", total, after.Acknowledged, float64(prefillElapsed.Microseconds())/1000.0)
	}
	return FinalizeResult(res, samples, elapsed)
}
