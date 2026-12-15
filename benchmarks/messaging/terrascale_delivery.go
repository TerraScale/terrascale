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
	queue := fmt.Sprintf("bench_%s_e2e", cfg.RunID)

	cycle := func(seq uint64) error {
		sendResp, err := client.sendOne(ctx, queue, pf.BuildBytes(seq))
		if err != nil {
			return err
		}
		if sendResp.ID == "" {
			return errors.New("empty send id")
		}
		rec, err := client.receive(ctx, queue, 1)
		if err != nil {
			return err
		}
		if len(rec.Messages) != 1 {
			return fmt.Errorf("receive returned %d messages", len(rec.Messages))
		}
		got := rec.Messages[0]
		if got.ID != sendResp.ID {
			return fmt.Errorf("received id %q != sent id %q", got.ID, sendResp.ID)
		}
		if err := pf.VerifyPayloadAny(got.Body, seq); err != nil {
			return err
		}
		return client.ack(ctx, queue, got.ID, got.Lease)
	}

	for i := 0; i < cfg.WarmupE2E; i++ {
		if err := cycle(uint64(i + 1)); err != nil {
			res.Error = fmt.Sprintf("warmup failed at %d: %v", i, err)
			return res
		}
	}

	samples := make([]int64, cfg.CountE2E)
	start := time.Now()
	for i := 0; i < cfg.CountE2E; i++ {
		seq := uint64(cfg.WarmupE2E + i + 1)
		t0 := time.Now()
		if err := cycle(seq); err != nil {
			res.Error = fmt.Sprintf("cycle failed at %d: %v", i, err)
			return res
		}
		samples[i] = time.Since(t0).Nanoseconds()
	}
	elapsed := time.Since(start)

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

	subConn, err := client.dialChannelWS(ctx, channel)
	if err != nil {
		res.Error = fmt.Sprintf("subscriber ws connect: %v", err)
		return res
	}
	defer func() { _ = subConn.Close() }()

	pubConn, err := client.dialChannelWS(ctx, channel)
	if err != nil {
		res.Error = fmt.Sprintf("publisher ws connect: %v", err)
		return res
	}
	defer func() { _ = pubConn.Close() }()

	pubErrCh := make(chan error, 1)
	startWSEchoDrainer(pubConn, pubErrCh)

	recvCh := make(chan tsChannelFrame, 4)
	subErrCh := make(chan error, 1)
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
				recvCh <- frame
			}
		}
	}()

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
	return FinalizeResult(res, samples, elapsed)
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
	ctx := context.Background()
	channel := fmt.Sprintf("bench_%s_psthr", cfg.RunID)

	subConn, err := client.dialChannelWS(ctx, channel)
	if err != nil {
		res.Error = fmt.Sprintf("subscriber ws connect: %v", err)
		return res
	}
	defer func() { _ = subConn.Close() }()

	pubConn, err := client.dialChannelWS(ctx, channel)
	if err != nil {
		res.Error = fmt.Sprintf("publisher ws connect: %v", err)
		return res
	}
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
	var warmOnce sync.Once
	var timedOnce sync.Once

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
			if frame.Op != "broadcast" || frame.Channel != channel {
				continue
			}
			if phase.Load() == 0 {
				if warmRecv.Add(1) >= int64(cfg.WarmupPubSubThr) {
					warmOnce.Do(func() { close(warmDone) })
				}
				continue
			}
			n := timedRecv.Add(1)
			if err := pf.VerifyPayloadAny(frame.Data, uint64(n)); err != nil {
				verifyErr.CompareAndSwap(nil, err)
			}
			if n >= int64(cfg.CountPubSubThr) {
				timedOnce.Do(func() { close(timedDone) })
			}
		}
	}()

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
	return FinalizeResult(res, nil, elapsed)
}
