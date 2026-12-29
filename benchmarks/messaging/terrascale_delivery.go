package main

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"sync"
	"sync/atomic"
	"time"

	"github.com/gorilla/websocket"
)

func runTSDurableE2E(client *tsClient, cfg BenchConfig, pf *PayloadFactory) ScenarioResult {
	res := ScenarioResult{
		Target:       "terrascale",
		Scenario:     "durable-e2e-roundtrip",
		Durability:   "wal(sync=normal)",
		Concurrency:  1,
		BatchSize:    1,
		WarmupMsgs:   cfg.WarmupE2E,
		Messages:     cfg.CountE2E,
		Operations:   cfg.CountE2E,
		PayloadBytes: pf.SampleBytes(),
	}
	ctx := context.Background()
	queue := tsE2EQueue(cfg)

	cycle := func(seq uint64) (cyclePhases, error) {
		var phases cyclePhases
		t0 := time.Now()
		sendResp, err := client.sendOne(ctx, queue, pf.BuildBytes(seq))
		if err != nil {
			return phases, err
		}
		if sendResp.ID == "" {
			return phases, errors.New("empty send id")
		}
		t1 := time.Now()
		rec, err := client.receive(ctx, queue, 1)
		if err != nil {
			return phases, err
		}
		if len(rec.Messages) != 1 {
			return phases, fmt.Errorf("receive returned %d messages", len(rec.Messages))
		}
		got := rec.Messages[0]
		if got.ID != sendResp.ID {
			return phases, fmt.Errorf("received id %q != sent id %q", got.ID, sendResp.ID)
		}
		if got.Attempt != 1 {
			return phases, fmt.Errorf("received attempt %d, expected 1", got.Attempt)
		}
		if err := pf.VerifyPayloadAny(got.Body, seq); err != nil {
			return phases, err
		}
		t2 := time.Now()
		if err := client.ack(ctx, queue, got.ID, got.Lease); err != nil {
			return phases, err
		}
		return cyclePhases{t1.Sub(t0), t2.Sub(t1), time.Since(t2)}, nil
	}

	for i := 0; i < cfg.WarmupE2E; i++ {
		if _, err := cycle(uint64(i + 1)); err != nil {
			res.Error = fmt.Sprintf("warmup failed at %d: %v", i, err)
			return res
		}
	}

	var before *leaderPlacement
	if cfg.MatchLeaders {
		var err error
		if before, err = observeTerraScaleLeaders(cfg, queue); err != nil {
			res.Error = fmt.Sprintf("observe queue leaders: %v", err)
			return res
		}
	}

	samples := make([]int64, cfg.CountE2E)
	phases := make([]cyclePhases, cfg.CountE2E)
	start := time.Now()
	for i := 0; i < cfg.CountE2E; i++ {
		seq := uint64(cfg.WarmupE2E + i + 1)
		t0 := time.Now()
		p, err := cycle(seq)
		if err != nil {
			res.Error = fmt.Sprintf("cycle failed at %d: %v", i, err)
			return res
		}
		samples[i] = time.Since(t0).Nanoseconds()
		phases[i] = p
	}
	elapsed := time.Since(start)
	res.PhasesMs = phaseStats([3]string{"send: HTTP, local DB commit, JetStream dispatch async", "receive: HTTP, awaits dispatch, JetStream pull, DB lease", "ack: HTTP, DB commit, JetStream double ack"}, phases)

	stats, err := client.getQueueStats(ctx, queue)
	if err != nil {
		res.Verified = false
		res.VerifyDetail = fmt.Sprintf("stats check failed: %v", err)
	} else if stats.Ready != 0 || stats.InFlight != 0 || stats.Acknowledged != int64(cfg.WarmupE2E+cfg.CountE2E) {
		res.Verified = false
		res.VerifyDetail = fmt.Sprintf("ready=%d inFlight=%d acked=%d expectedAcked=%d", stats.Ready, stats.InFlight, stats.Acknowledged, cfg.WarmupE2E+cfg.CountE2E)
	} else {
		res.Verified = true
		res.VerifyDetail = fmt.Sprintf("acked=%d ready=0 inFlight=0 all payloads verified", stats.Acknowledged)
	}
	if res.Verified && before != nil {
		after, err := observeTerraScaleLeaders(cfg, queue)
		switch {
		case err != nil:
			res.Verified = false
			res.VerifyDetail = fmt.Sprintf("observe queue leaders: %v", err)
		case *after != *before:
			res.Verified = false
			res.VerifyDetail = fmt.Sprintf("queue leaders moved during the run: was %s, now %s", before, after)
		default:
			*cfg.Leaders = *after
			res.VerifyDetail += fmt.Sprintf(", R%d %s observed and not steered", cfg.NatsReplicas, after)
		}
	}
	return FinalizeResult(res, samples, elapsed)
}

func startWSEchoDrainer(conn *websocket.Conn, errCh chan<- error) {
	go func() {
		for {
			_, raw, err := conn.ReadMessage()
			if err != nil {
				return
			}
			var frame tsChannelFrame
			if json.Unmarshal(raw, &frame) == nil && frame.Op == "error" {
				select {
				case errCh <- fmt.Errorf("ws publisher error: code=%q msg=%q", frame.Code, frame.Message):
				default:
				}
				return
			}
		}
	}()
}

func runTSPubSubLatency(client *tsClient, cfg BenchConfig, pf *PayloadFactory) ScenarioResult {
	res := ScenarioResult{
		Target:       "terrascale",
		Scenario:     "pubsub-latency",
		Durability:   "ws-memory",
		Concurrency:  1,
		BatchSize:    1,
		WarmupMsgs:   cfg.WarmupPubSubLat,
		Messages:     cfg.CountPubSubLat,
		Operations:   cfg.CountPubSubLat,
		PayloadBytes: pf.SampleBytes(),
	}
	ctx := context.Background()
	channel := fmt.Sprintf("bench_%s_pslat", cfg.RunID)

	subConn, pubConn, err := dialTSPubSub(ctx, cfg, client, channel)
	if err != nil {
		res.Error = err.Error()
		return res
	}
	defer func() { _ = subConn.Close() }()
	defer func() { _ = pubConn.Close() }()

	pubErrCh := make(chan error, 1)
	startWSEchoDrainer(pubConn, pubErrCh)

	recvCh := make(chan tsChannelFrame, 4)
	subErrCh := make(chan error, 1)
	ready := make(chan struct{})
	var readyOnce atomic.Bool
	var received atomic.Int64
	go func() {
		for {
			_, raw, rerr := subConn.ReadMessage()
			if rerr != nil {
				select {
				case subErrCh <- rerr:
				default:
				}
				return
			}
			var frame tsChannelFrame
			if uerr := json.Unmarshal(raw, &frame); uerr != nil {
				select {
				case subErrCh <- uerr:
				default:
				}
				return
			}
			if frame.Op == "error" {
				select {
				case subErrCh <- fmt.Errorf("ws subscriber error: code=%q msg=%q", frame.Code, frame.Message):
				default:
				}
				return
			}
			if frame.Op == "broadcast" && frame.Channel == channel {
				if cfg.CrossRegion && frame.Event == probeEvent {
					signalOnce(&readyOnce, ready)
					continue
				}
				received.Add(1)
				recvCh <- frame
			}
		}
	}()
	if cfg.CrossRegion {
		if err := awaitTSInterest(cfg, pubConn, channel, ready, pubErrCh, subErrCh); err != nil {
			res.Error = err.Error()
			return res
		}
	}

	step := func(seq uint64) (int64, error) {
		frameBytes, _ := json.Marshal(tsChannelFrame{
			Op:      "broadcast",
			Channel: channel,
			Event:   "bench",
			Data:    json.RawMessage(pf.BuildBytes(seq)),
		})
		t0 := time.Now()
		if err := pubConn.WriteMessage(websocket.TextMessage, frameBytes); err != nil {
			return 0, err
		}
		select {
		case got := <-recvCh:
			dur := time.Since(t0).Nanoseconds()
			if cfg.CrossRegion && got.Event != "bench" {
				return 0, fmt.Errorf("received event %q for seq=%d, expected bench", got.Event, seq)
			}
			if err := pf.VerifyPayloadAny(got.Data, seq); err != nil {
				return 0, err
			}
			return dur, nil
		case perr := <-pubErrCh:
			return 0, perr
		case serr := <-subErrCh:
			return 0, serr
		case <-time.After(cfg.PubSubTimeout):
			return 0, fmt.Errorf("timeout waiting for seq=%d", seq)
		}
	}

	for i := 0; i < cfg.WarmupPubSubLat; i++ {
		if _, err := step(uint64(i + 1)); err != nil {
			res.Error = fmt.Sprintf("warmup failed at %d: %v", i, err)
			return res
		}
	}

	samples := make([]int64, cfg.CountPubSubLat)
	start := time.Now()
	for i := 0; i < cfg.CountPubSubLat; i++ {
		seq := uint64(cfg.WarmupPubSubLat + i + 1)
		ns, err := step(seq)
		if err != nil {
			res.Error = fmt.Sprintf("step failed at %d: %v", i, err)
			return res
		}
		samples[i] = ns
	}
	elapsed := time.Since(start)

	res.Verified = true
	res.VerifyDetail = fmt.Sprintf("delivered=%d/%d all payloads verified", cfg.CountPubSubLat, cfg.CountPubSubLat)
	if cfg.CrossRegion {
		total := int64(cfg.WarmupPubSubLat + cfg.CountPubSubLat)
		err := checkCrossRegionLatency(cfg, samples)
		if err == nil {
			err = checkNoExtra(cfg, "frames", received.Load, total)
		}
		if err == nil {
			err = firstError(pubErrCh, subErrCh)
		}
		if err != nil {
			res.Verified = false
			res.VerifyDetail = err.Error()
		} else {
			res.VerifyDetail = fmt.Sprintf("delivered=%d/%d in order, no extras, every sample above the %s one-way floor, %s", total, total, cfg.oneWayFloor(), tsRouteLabel(cfg))
		}
	}
	return FinalizeResult(res, samples, elapsed)
}

func firstError(chans ...<-chan error) error {
	for _, ch := range chans {
		select {
		case err := <-ch:
			return err
		default:
		}
	}
	return nil
}

func pendingFrameLimit(pf *PayloadFactory) int {
	return min(65_536, (64<<20)/(pf.SampleBytes()+512))
}

func runTSPubSubThroughput(client *tsClient, cfg BenchConfig, pf *PayloadFactory) ScenarioResult {
	res := ScenarioResult{
		Target:       "terrascale",
		Scenario:     "pubsub-throughput",
		Durability:   "ws-memory",
		Concurrency:  1,
		BatchSize:    1,
		WarmupMsgs:   cfg.WarmupPubSubThr,
		Messages:     cfg.CountPubSubThr,
		Operations:   cfg.CountPubSubThr,
		PayloadBytes: pf.SampleBytes(),
	}
	if cfg.SDKBatchSize > 0 {
		return runSDKThroughput(res, cfg, pf)
	}

	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	channel := fmt.Sprintf("bench_%s_psthr", cfg.RunID)

	subConn, pubConn, err := dialTSPubSub(ctx, cfg, client, channel)
	if err != nil {
		res.Error = err.Error()
		return res
	}
	defer func() { _ = subConn.Close() }()
	defer func() { _ = pubConn.Close() }()

	pubErrCh := make(chan error, 1)
	startWSEchoDrainer(pubConn, pubErrCh)

	var phase atomic.Int32
	var warmRecv atomic.Int64
	var timedRecv atomic.Int64
	var verifyErr atomic.Value
	warmDone := make(chan struct{})
	timedDone := make(chan struct{})
	subErrCh := make(chan error, 1)
	ready := make(chan struct{})
	var readyOnce atomic.Bool
	var warmOnce sync.Once
	var timedOnce sync.Once

	pending := make(chan []byte, pendingFrameLimit(pf))
	go func() {
		defer close(pending)
		for {
			_, raw, rerr := subConn.ReadMessage()
			if rerr != nil {
				select {
				case subErrCh <- fmt.Errorf("subscriber stopped after %d warmup and %d timed frames: %w", warmRecv.Load(), timedRecv.Load(), rerr):
				default:
				}
				return
			}
			select {
			case pending <- raw:
			case <-ctx.Done():
				return
			}
		}
	}()
	go func() {
		for raw := range pending {
			if ctx.Err() != nil {
				return
			}
			var frame tsFrame[BenchPayload]
			if uerr := json.Unmarshal(raw, &frame); uerr != nil {
				select {
				case subErrCh <- uerr:
				default:
				}
				return
			}
			if frame.Op == "error" {
				select {
				case subErrCh <- fmt.Errorf("ws subscriber error: code=%q msg=%q", frame.Code, frame.Message):
				default:
				}
				return
			}
			if frame.Op != "broadcast" || frame.Channel != channel {
				continue
			}
			if cfg.CrossRegion && frame.Event == probeEvent {
				signalOnce(&readyOnce, ready)
				continue
			}
			if phase.Load() == 0 {
				n := warmRecv.Add(1)
				if frame.Event != "bench" {
					verifyErr.CompareAndSwap(nil, fmt.Errorf("warmup frame %d has event %q, expected bench", n, frame.Event))
				}
				if err := pf.verifyPayload(frame.Data, uint64(n)); err != nil {
					verifyErr.CompareAndSwap(nil, fmt.Errorf("warmup: %w", err))
				}
				if n >= int64(cfg.WarmupPubSubThr) {
					warmOnce.Do(func() { close(warmDone) })
				}
				continue
			}
			n := timedRecv.Add(1)
			if frame.Event != "bench" {
				verifyErr.CompareAndSwap(nil, fmt.Errorf("frame %d has event %q, expected bench", n, frame.Event))
			}
			if err := pf.verifyPayload(frame.Data, uint64(n)); err != nil {
				verifyErr.CompareAndSwap(nil, err)
			}
			if n >= int64(cfg.CountPubSubThr) {
				timedOnce.Do(func() { close(timedDone) })
			}
		}
	}()
	if cfg.CrossRegion {
		if err := awaitTSInterest(cfg, pubConn, channel, ready, pubErrCh, subErrCh); err != nil {
			res.Error = err.Error()
			return res
		}
	}

	if cfg.WarmupPubSubThr == 0 {
		warmOnce.Do(func() { close(warmDone) })
	}
	for i := 0; i < cfg.WarmupPubSubThr; i++ {
		fb, _ := json.Marshal(tsChannelFrame{
			Op:      "broadcast",
			Channel: channel,
			Event:   "bench",
			Data:    json.RawMessage(pf.BuildBytes(uint64(i + 1))),
		})
		if err := pubConn.WriteMessage(websocket.TextMessage, fb); err != nil {
			res.Error = fmt.Sprintf("warmup write failed at %d: %v", i, err)
			return res
		}
	}
	select {
	case <-warmDone:
	case perr := <-pubErrCh:
		res.Error = perr.Error()
		return res
	case serr := <-subErrCh:
		res.Error = serr.Error()
		return res
	case <-time.After(cfg.PubSubTimeout):
		res.Error = fmt.Sprintf("warmup timeout: received %d/%d", warmRecv.Load(), cfg.WarmupPubSubThr)
		return res
	}

	frames := make([][]byte, cfg.CountPubSubThr)
	for i := 0; i < cfg.CountPubSubThr; i++ {
		frames[i], _ = json.Marshal(tsChannelFrame{
			Op:      "broadcast",
			Channel: channel,
			Event:   "bench",
			Data:    json.RawMessage(pf.BuildBytes(uint64(i + 1))),
		})
	}

	phase.Store(1)
	start := time.Now()
	for i := 0; i < cfg.CountPubSubThr; i++ {
		if err := pubConn.WriteMessage(websocket.TextMessage, frames[i]); err != nil {
			res.Error = fmt.Sprintf("write failed at %d: %v", i, err)
			return res
		}
	}
	select {
	case <-timedDone:
	case perr := <-pubErrCh:
		res.Error = perr.Error()
		return res
	case serr := <-subErrCh:
		res.Error = serr.Error()
		return res
	case <-time.After(cfg.PubSubTimeout):
		res.Verified = false
		res.VerifyDetail = fmt.Sprintf("delivered=%d/%d (timed out)", timedRecv.Load(), cfg.CountPubSubThr)
		res.Error = res.VerifyDetail
		return res
	}
	elapsed := time.Since(start)

	if v := verifyErr.Load(); v != nil {
		res.Verified = false
		res.VerifyDetail = v.(error).Error()
	} else {
		res.Verified = true
		res.VerifyDetail = fmt.Sprintf("delivered=%d/%d all sequences verified", timedRecv.Load(), cfg.CountPubSubThr)
	}
	if res.Verified && cfg.CrossRegion {
		err := checkNoExtra(cfg, "timed frames", timedRecv.Load, int64(cfg.CountPubSubThr))
		if err == nil && warmRecv.Load() != int64(cfg.WarmupPubSubThr) {
			err = fmt.Errorf("warmup: received %d, expected exactly %d", warmRecv.Load(), cfg.WarmupPubSubThr)
		}
		if err == nil {
			if v := verifyErr.Load(); v != nil {
				err = v.(error)
			}
		}
		if err == nil && elapsed < cfg.oneWayFloor() {
			err = fmt.Errorf("finished in %s, below the %s one-way floor", elapsed, cfg.oneWayFloor())
		}
		if err == nil {
			err = firstError(pubErrCh, subErrCh)
		}
		if err != nil {
			res.Verified = false
			res.VerifyDetail = err.Error()
		} else {
			res.VerifyDetail = fmt.Sprintf("delivered=%d+%d warmup, every sequence in order, no extras, %s", cfg.CountPubSubThr, cfg.WarmupPubSubThr, tsRouteLabel(cfg))
		}
	}
	return FinalizeResult(res, nil, elapsed)
}
