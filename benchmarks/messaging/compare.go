package main

import (
	"bytes"
	"context"
	"encoding/json"
	"fmt"
	"os"
	"runtime"
	"strings"
	"sync"
	"sync/atomic"
	"time"
)

type CompareReport struct {
	Mode         string           `json:"mode"`
	RunID        string           `json:"runId"`
	TimestampUTC string           `json:"timestampUtc"`
	PayloadBytes int              `json:"payloadBytes"`
	DrainCount   int              `json:"drainCount"`
	NumCPU       int              `json:"numCpu"`
	GoVersion    string           `json:"goVersion"`
	TSBaseURL    string           `json:"tsBaseUrl"`
	NatsReplicas int              `json:"natsReplicas"`
	Durability   string           `json:"durability"`
	Results      []ScenarioResult `json:"results"`
}

func runCompareModes(cfg BenchConfig, modeLabel string, drainCount int, scenariosRaw string) error {
	selected := parseCompareScenarios(scenariosRaw)
	if selected == nil {
		return fmt.Errorf("no valid compare scenarios selected from %q", scenariosRaw)
	}
	pf := NewPayloadFactory(cfg.PayloadBytes)
	client := newTSClient(cfg)
	defer client.Close()

	durability := compareDurabilityLabel(modeLabel)
	report := CompareReport{
		Mode:         modeLabel,
		RunID:        cfg.RunID,
		TimestampUTC: time.Now().UTC().Format(time.RFC3339),
		PayloadBytes: pf.SampleBytes(),
		DrainCount:   drainCount,
		NumCPU:       runtime.NumCPU(),
		GoVersion:    runtime.Version(),
		TSBaseURL:    cfg.TSBaseURL,
		NatsReplicas: cfg.NatsReplicas,
		Durability:   durability,
	}

	ctx := context.Background()
	order := []struct {
		name string
		fn   func(context.Context, *tsClient, BenchConfig, *PayloadFactory, string, int) ScenarioResult
	}{
		{"single-send-c1", runCmpSingleSendC1},
		{"single-send-c64", runCmpSingleSendC64},
		{"batch-send-100", runCmpBatchSend100},
		{"recv-ack-c1", runCmpRecvAckC1},
		{"recv-ack-c64", runCmpRecvAckC64},
		{"send-recv-ack", runCmpSendRecvAck},
		{"wakeup-latency", runCmpWakeupLatency},
		{"drain-100k", runCmpDrain},
	}

	for _, sc := range order {
		if !selected[sc.name] {
			continue
		}
		res := sc.fn(ctx, client, cfg, pf, durability, drainCount)
		res.Target = modeLabel
		report.Results = append(report.Results, res)
		fmt.Printf("[%s p=%dB] %-16s msgs=%-6d msgs/s=%-9.0f ops/s=%-9.0f p50=%-7.3fms p99=%-7.3fms verified=%v (%s) %s\n",
			modeLabel, pf.SampleBytes(), res.Scenario, res.Messages, res.MsgsPerSec, res.OpsPerSec,
			res.LatencyMs.P50, res.LatencyMs.P99, res.Verified, res.VerifyDetail, res.Error)
	}

	if cfg.JSONOut != "" {
		data, err := json.MarshalIndent(report, "", "  ")
		if err != nil {
			return err
		}
		if err := os.WriteFile(cfg.JSONOut, append(data, '\n'), 0o644); err != nil {
			return err
		}
	}

	for _, r := range report.Results {
		if r.Error != "" || !r.Verified {
			return fmt.Errorf("scenario %s failed: verified=%v err=%q detail=%q", r.Scenario, r.Verified, r.Error, r.VerifyDetail)
		}
	}
	return nil
}

func compareDurabilityLabel(mode string) string {
	switch mode {
	case "db":
		return "sqlite-wal(sync=normal)"
	case "nats-r1":
		return "sqlite-wal(sync=normal)+js-r1(file,sync=2m)"
	case "nats-r3":
		return "sqlite-wal(sync=normal)+js-r3(file,sync=2m,raft)"
	default:
		return "sqlite-wal(sync=normal)+" + mode
	}
}

func parseCompareScenarios(raw string) map[string]bool {
	all := []string{
		"single-send-c1",
		"single-send-c64",
		"batch-send-100",
		"recv-ack-c1",
		"recv-ack-c64",
		"send-recv-ack",
		"wakeup-latency",
		"drain-100k",
	}
	valid := make(map[string]bool, len(all))
	for _, s := range all {
		valid[s] = true
	}
	trimmed := strings.TrimSpace(raw)
	if trimmed == "" || trimmed == "all" {
		return valid
	}
	out := make(map[string]bool)
	for _, part := range strings.Split(trimmed, ",") {
		name := strings.TrimSpace(part)
		if name == "" {
			continue
		}
		if !valid[name] {
			return nil
		}
		out[name] = true
	}
	if len(out) == 0 {
		return nil
	}
	return out
}

func verifyAndAckAll(ctx context.Context, client *tsClient, pf *PayloadFactory, queue string, expected int, exactOrder bool, workers int) (bool, string) {
	stats, err := client.getQueueStats(ctx, queue)
	if err != nil {
		return false, fmt.Sprintf("stats error: %v", err)
	}
	if stats.Enqueued != int64(expected) || stats.Ready != int64(expected) {
		return false, fmt.Sprintf("pre-drain mismatch: enqueued=%d ready=%d want=%d", stats.Enqueued, stats.Ready, expected)
	}
	seen := make([]atomic.Int32, expected+1)
	var received atomic.Int64
	var acked atomic.Int64
	var firstErr firstFailure
	var wg sync.WaitGroup
	var orderPos atomic.Int64
	if exactOrder {
		workers = 1
	}
	for w := 0; w < workers; w++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			for {
				if firstErr.Load() != nil {
					return
				}
				if received.Load() >= int64(expected) {
					return
				}
				rec, err := client.receiveWithWait(ctx, queue, 100, 1000)
				if err != nil {
					firstErr.Store(err)
					return
				}
				if len(rec.Messages) == 0 {
					if received.Load() >= int64(expected) {
						return
					}
					continue
				}
				for _, msg := range rec.Messages {
					var p BenchPayload
					if err := json.Unmarshal(msg.Body, &p); err != nil {
						firstErr.Store(fmt.Errorf("bad json: %w", err))
						return
					}
					if p.Seq == 0 || p.Seq > uint64(expected) {
						firstErr.Store(fmt.Errorf("out of range seq=%d", p.Seq))
						return
					}
					if msg.Attempt != 1 {
						firstErr.Store(fmt.Errorf("unexpected attempt=%d seq=%d", msg.Attempt, p.Seq))
						return
					}
					if !bytes.Equal(msg.Body, pf.BuildBytes(p.Seq)) {
						firstErr.Store(fmt.Errorf("payload mismatch seq=%d", p.Seq))
						return
					}
					if exactOrder {
						pos := orderPos.Add(1)
						if p.Seq != uint64(pos) {
							firstErr.Store(fmt.Errorf("order mismatch got=%d want=%d", p.Seq, pos))
							return
						}
					}
					if seen[p.Seq].Add(1) != 1 {
						firstErr.Store(fmt.Errorf("duplicate seq=%d", p.Seq))
						return
					}
					received.Add(1)
					if err := client.ack(ctx, queue, msg.ID, msg.Lease); err != nil {
						firstErr.Store(fmt.Errorf("ack failed seq=%d: %w", p.Seq, err))
						return
					}
					acked.Add(1)
				}
			}
		}()
	}
	wg.Wait()
	if err := firstErr.Load(); err != nil {
		return false, err.Error()
	}
	if received.Load() != int64(expected) || acked.Load() != int64(expected) {
		return false, fmt.Sprintf("count mismatch: received=%d acked=%d want=%d", received.Load(), acked.Load(), expected)
	}
	after, err := client.getQueueStats(ctx, queue)
	if err != nil {
		return false, fmt.Sprintf("post-drain stats error: %v", err)
	}
	if after.Ready != 0 || after.InFlight != 0 || after.Acknowledged != int64(expected) {
		return false, fmt.Sprintf("post-drain mismatch: ready=%d inFlight=%d acked=%d want=%d", after.Ready, after.InFlight, after.Acknowledged, expected)
	}
	return true, fmt.Sprintf("verified=%d acked=%d exactOrder=%v", expected, after.Acknowledged, exactOrder)
}

func (c *tsClient) receiveWithWait(ctx context.Context, queue string, limit int, waitMs int) (tsReceiveResponse, error) {
	reqBytes, err := json.Marshal(tsReceiveRequest{Limit: limit, WaitMs: waitMs})
	if err != nil {
		return tsReceiveResponse{}, err
	}
	var resp tsReceiveResponse
	err = c.doJSON(ctx, "POST", "/queues/"+escapeQueue(queue)+"/receive", reqBytes, &resp)
	return resp, err
}

func escapeQueue(queue string) string {
	return queue
}

func prefillQueue(ctx context.Context, client *tsClient, pf *PayloadFactory, queue string, total int, batchSize int, workers int) (time.Duration, error) {
	batches := (total + batchSize - 1) / batchSize
	var firstErr firstFailure
	var next atomic.Int64
	var wg sync.WaitGroup
	start := time.Now()
	for w := 0; w < workers; w++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			for {
				b := int(next.Add(1) - 1)
				if b >= batches || firstErr.Load() != nil {
					return
				}
				startSeq := b*batchSize + 1
				size := batchSize
				if startSeq+size-1 > total {
					size = total - startSeq + 1
				}
				payloads := buildBatchPayloads(pf, uint64(startSeq), size)
				resp, err := client.sendBatch(ctx, queue, payloads)
				if err != nil {
					firstErr.Store(fmt.Errorf("prefill batch %d failed: %w", b, err))
					return
				}
				if err := validateBatchResponse(resp, size); err != nil {
					firstErr.Store(fmt.Errorf("prefill batch %d invalid: %w", b, err))
					return
				}
			}
		}()
	}
	wg.Wait()
	return time.Since(start), firstErr.Load()
}

func runCmpSingleSendC1(ctx context.Context, client *tsClient, cfg BenchConfig, pf *PayloadFactory, durability string, _ int) ScenarioResult {
	warmup, count := 100, 1000
	res := ScenarioResult{
		Scenario:     "single-send-c1",
		Durability:   durability,
		Concurrency:  1,
		BatchSize:    1,
		WarmupMsgs:   warmup,
		Messages:     count,
		Operations:   count,
		PayloadBytes: pf.SampleBytes(),
	}
	queue := fmt.Sprintf("cmp_%s_ss1", cfg.RunID)
	for i := 0; i < warmup; i++ {
		resp, err := client.sendOne(ctx, queue, pf.BuildBytes(uint64(i+1)))
		if err != nil || resp.ID == "" || resp.Duplicate {
			res.Error = fmt.Sprintf("warmup %d err=%v id=%q dup=%v", i, err, resp.ID, resp.Duplicate)
			return res
		}
	}
	samples := make([]int64, count)
	start := time.Now()
	for i := 0; i < count; i++ {
		payload := pf.BuildBytes(uint64(warmup + i + 1))
		t0 := time.Now()
		resp, err := client.sendOne(ctx, queue, payload)
		samples[i] = time.Since(t0).Nanoseconds()
		if err != nil || resp.ID == "" || resp.Duplicate {
			res.Error = fmt.Sprintf("send %d err=%v id=%q dup=%v", i, err, resp.ID, resp.Duplicate)
			return res
		}
	}
	elapsed := time.Since(start)
	res.Verified, res.VerifyDetail = verifyAndAckAll(ctx, client, pf, queue, warmup+count, true, 1)
	return FinalizeResult(res, samples, elapsed)
}

func runCmpSingleSendC64(ctx context.Context, client *tsClient, cfg BenchConfig, pf *PayloadFactory, durability string, _ int) ScenarioResult {
	workers, warmup, count := 64, 256, 2000
	res := ScenarioResult{
		Scenario:     "single-send-c64",
		Durability:   durability,
		Concurrency:  workers,
		BatchSize:    1,
		WarmupMsgs:   warmup,
		Messages:     count,
		Operations:   count,
		PayloadBytes: pf.SampleBytes(),
	}
	queue := fmt.Sprintf("cmp_%s_ss64", cfg.RunID)
	var firstErr firstFailure
	var wg sync.WaitGroup
	for w := 0; w < workers; w++ {
		wg.Add(1)
		go func(idx int) {
			defer wg.Done()
			for i := idx; i < warmup; i += workers {
				resp, err := client.sendOne(ctx, queue, pf.BuildBytes(uint64(i+1)))
				if err != nil || resp.ID == "" || resp.Duplicate {
					firstErr.Store(fmt.Errorf("warmup %d err=%v id=%q dup=%v", i, err, resp.ID, resp.Duplicate))
					return
				}
			}
		}(w)
	}
	wg.Wait()
	if err := firstErr.Load(); err != nil {
		res.Error = err.Error()
		return res
	}
	samples := make([]int64, count)
	start := time.Now()
	for w := 0; w < workers; w++ {
		wg.Add(1)
		go func(idx int) {
			defer wg.Done()
			for i := idx; i < count; i += workers {
				payload := pf.BuildBytes(uint64(warmup + i + 1))
				t0 := time.Now()
				resp, err := client.sendOne(ctx, queue, payload)
				samples[i] = time.Since(t0).Nanoseconds()
				if err != nil || resp.ID == "" || resp.Duplicate {
					firstErr.Store(fmt.Errorf("send %d err=%v id=%q dup=%v", i, err, resp.ID, resp.Duplicate))
					return
				}
			}
		}(w)
	}
	wg.Wait()
	elapsed := time.Since(start)
	if err := firstErr.Load(); err != nil {
		res.Error = err.Error()
		return res
	}
	res.Verified, res.VerifyDetail = verifyAndAckAll(ctx, client, pf, queue, warmup+count, false, 32)
	return FinalizeResult(res, samples, elapsed)
}

func runCmpBatchSend100(ctx context.Context, client *tsClient, cfg BenchConfig, pf *PayloadFactory, durability string, _ int) ScenarioResult {
	batchSize, warmupBatches, countBatches := 100, 5, 50
	res := ScenarioResult{
		Scenario:     "batch-send-100",
		Durability:   durability,
		Concurrency:  1,
		BatchSize:    batchSize,
		WarmupMsgs:   warmupBatches * batchSize,
		Messages:     countBatches * batchSize,
		Operations:   countBatches,
		PayloadBytes: pf.SampleBytes(),
	}
	queue := fmt.Sprintf("cmp_%s_b100", cfg.RunID)
	for b := 0; b < warmupBatches; b++ {
		resp, err := client.sendBatch(ctx, queue, buildBatchPayloads(pf, uint64(b*batchSize+1), batchSize))
		if err != nil {
			res.Error = err.Error()
			return res
		}
		if err := validateBatchResponse(resp, batchSize); err != nil {
			res.Error = err.Error()
			return res
		}
	}
	samples := make([]int64, countBatches)
	start := time.Now()
	for b := 0; b < countBatches; b++ {
		payloads := buildBatchPayloads(pf, uint64((warmupBatches+b)*batchSize+1), batchSize)
		t0 := time.Now()
		resp, err := client.sendBatch(ctx, queue, payloads)
		samples[b] = time.Since(t0).Nanoseconds()
		if err != nil {
			res.Error = err.Error()
			return res
		}
		if err := validateBatchResponse(resp, batchSize); err != nil {
			res.Error = err.Error()
			return res
		}
	}
	elapsed := time.Since(start)
	res.Verified, res.VerifyDetail = verifyAndAckAll(ctx, client, pf, queue, (warmupBatches+countBatches)*batchSize, true, 1)
	return FinalizeResult(res, samples, elapsed)
}

func runCmpRecvAckC1(ctx context.Context, client *tsClient, cfg BenchConfig, pf *PayloadFactory, durability string, _ int) ScenarioResult {
	warmup, count := 100, 1000
	total := warmup + count
	res := ScenarioResult{
		Scenario:     "recv-ack-c1",
		Durability:   durability,
		Concurrency:  1,
		BatchSize:    1,
		WarmupMsgs:   warmup,
		Messages:     count,
		Operations:   count,
		PayloadBytes: pf.SampleBytes(),
	}
	queue := fmt.Sprintf("cmp_%s_ra1", cfg.RunID)
	if _, err := prefillQueue(ctx, client, pf, queue, total, 100, 1); err != nil {
		res.Error = err.Error()
		return res
	}
	samples := make([]int64, count)
	phases := make([]cyclePhases, count)
	var start time.Time
	for i := 0; i < total; i++ {
		t0 := time.Now()
		if i == warmup {
			start = t0
		}
		rec, err := client.receiveWithWait(ctx, queue, 1, 5000)
		t1 := time.Now()
		if err != nil || len(rec.Messages) != 1 {
			res.Error = fmt.Sprintf("recv %d err=%v len=%d", i, err, len(rec.Messages))
			return res
		}
		msg := rec.Messages[0]
		if msg.Attempt != 1 || !bytes.Equal(msg.Body, pf.BuildBytes(uint64(i+1))) {
			res.Error = fmt.Sprintf("verify %d attempt=%d payload mismatch", i, msg.Attempt)
			return res
		}
		t2 := time.Now()
		if err := client.ack(ctx, queue, msg.ID, msg.Lease); err != nil {
			res.Error = fmt.Sprintf("ack %d err=%v", i, err)
			return res
		}
		t3 := time.Now()
		if i >= warmup {
			idx := i - warmup
			samples[idx] = t3.Sub(t0).Nanoseconds()
			phases[idx] = cyclePhases{t1.Sub(t0), t2.Sub(t1), t3.Sub(t2)}
		}
	}
	elapsed := time.Since(start)
	res.PhasesMs = phaseStats([3]string{"receive", "verify", "ack"}, phases)
	after, err := client.getQueueStats(ctx, queue)
	if err != nil {
		res.VerifyDetail = err.Error()
	} else if after.Ready != 0 || after.InFlight != 0 || after.Acknowledged != int64(total) {
		res.VerifyDetail = fmt.Sprintf("post mismatch ready=%d inFlight=%d acked=%d want=%d", after.Ready, after.InFlight, after.Acknowledged, total)
	} else {
		res.Verified = true
		res.VerifyDetail = fmt.Sprintf("verified=%d acked=%d exactOrder=true", total, after.Acknowledged)
	}
	return FinalizeResult(res, samples, elapsed)
}
