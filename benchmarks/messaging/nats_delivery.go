package main

import (
	"context"
	"errors"
	"fmt"
	"sync"
	"sync/atomic"
	"time"

	"github.com/nats-io/nats.go"
	"github.com/nats-io/nats.go/jetstream"
)

func runNatsDurableE2E(cfg BenchConfig, pf *PayloadFactory, url string) ScenarioResult {
	res := ScenarioResult{
		Target:       "nats",
		Scenario:     "durable-e2e-roundtrip",
		Durability:   natsDurabilityLabel(cfg),
		Concurrency:  1,
		BatchSize:    1,
		WarmupMsgs:   cfg.WarmupE2E,
		Messages:     cfg.CountE2E,
		Operations:   cfg.CountE2E,
		PayloadBytes: pf.SampleBytes(),
	}
	nc, err := nats.Connect(url)
	if err != nil {
		res.Error = err.Error()
		return res
	}
	defer nc.Close()

	js, err := jetstream.New(nc)
	if err != nil {
		res.Error = err.Error()
		return res
	}

	ctx := context.Background()
	streamName := fmt.Sprintf("BENCH_E2E_%s", cfg.RunID)
	subj := fmt.Sprintf("bench.%s.e2e", cfg.RunID)
	stream, err := cfg.createBenchStream(ctx, js, streamName, subj)
	if err != nil {
		res.Error = err.Error()
		return res
	}
	defer func() { _ = js.DeleteStream(context.Background(), streamName) }()

	cons, err := stream.CreateOrUpdateConsumer(ctx, jetstream.ConsumerConfig{
		Durable:   fmt.Sprintf("c_%s", cfg.RunID),
		Replicas:  cfg.NatsReplicas,
		AckPolicy: jetstream.AckExplicitPolicy,
	})
	if err != nil {
		res.Error = err.Error()
		return res
	}

	cycle := func(seq uint64) error {
		pctx, cancel := context.WithTimeout(ctx, cfg.RequestTimeout)
		_, err := js.Publish(pctx, subj, pf.BuildBytes(seq))
		cancel()
		if err != nil {
			return err
		}
		batch, err := cons.Fetch(1, jetstream.FetchMaxWait(cfg.RequestTimeout))
		if err != nil {
			return err
		}
		var got jetstream.Msg
		for msg := range batch.Messages() {
			got = msg
		}
		if batch.Error() != nil {
			return batch.Error()
		}
		if got == nil {
			return errors.New("fetch returned 0 messages")
		}
		if err := pf.VerifyPayloadBytes(got.Data(), seq); err != nil {
			return err
		}
		actx, acancel := context.WithTimeout(ctx, cfg.RequestTimeout)
		err = got.DoubleAck(actx)
		acancel()
		return err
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

	info, err := stream.Info(ctx)
	if err == nil {
		err = cfg.checkReplication(info.Config.Replicas, info.Cluster)
	}
	if err != nil {
		res.VerifyDetail = fmt.Sprintf("stream verification failed: %v", err)
		return FinalizeResult(res, samples, elapsed)
	}
	cinfo, err := cons.Info(ctx)
	if err == nil {
		err = cfg.checkReplication(cinfo.Config.Replicas, cinfo.Cluster)
	}
	if err != nil {
		res.Verified = false
		res.VerifyDetail = fmt.Sprintf("consumer info failed: %v", err)
	} else if cinfo.NumAckPending != 0 {
		res.Verified = false
		res.VerifyDetail = fmt.Sprintf("ackPending=%d expected=0", cinfo.NumAckPending)
	} else {
		res.Verified = true
		res.VerifyDetail = fmt.Sprintf("acked=%d ackPending=0 payload verified", cfg.CountE2E)
	}
	return FinalizeResult(res, samples, elapsed)
}

func runNatsPubSubLatency(cfg BenchConfig, pf *PayloadFactory, url string) ScenarioResult {
	res := ScenarioResult{
		Target:       "nats",
		Scenario:     "pubsub-latency",
		Durability:   "core-memory",
		Concurrency:  1,
		BatchSize:    1,
		WarmupMsgs:   cfg.WarmupPubSubLat,
		Messages:     cfg.CountPubSubLat,
		Operations:   cfg.CountPubSubLat,
		PayloadBytes: pf.SampleBytes(),
	}
	ncPub, err := nats.Connect(url)
	if err != nil {
		res.Error = err.Error()
		return res
	}
	defer ncPub.Close()

	ncSub, err := nats.Connect(url)
	if err != nil {
		res.Error = err.Error()
		return res
	}
	defer ncSub.Close()

	subj := fmt.Sprintf("bench.%s.pslat", cfg.RunID)
	recvCh := make(chan []byte, 4)
	sub, err := ncSub.Subscribe(subj, func(m *nats.Msg) {
		cp := make([]byte, len(m.Data))
		copy(cp, m.Data)
		recvCh <- cp
	})
	if err != nil {
		res.Error = err.Error()
		return res
	}
	defer func() { _ = sub.Unsubscribe() }()
	if err := ncSub.FlushTimeout(cfg.RequestTimeout); err != nil {
		res.Error = err.Error()
		return res
	}

	step := func(seq uint64) (int64, error) {
		payload := pf.BuildBytes(seq)
		t0 := time.Now()
		if err := ncPub.Publish(subj, payload); err != nil {
			return 0, err
		}
		select {
		case got := <-recvCh:
			dur := time.Since(t0).Nanoseconds()
			if err := pf.VerifyPayloadBytes(got, seq); err != nil {
				return 0, err
			}
			return dur, nil
		case <-time.After(cfg.PubSubTimeout):
			return 0, fmt.Errorf("timeout waiting for seq=%d", seq)
		}
	}

	for i := 0; i < cfg.WarmupPubSubLat; i++ {
		if _, err := step(uint64(i + 1)); err != nil {
			res.Error = fmt.Sprintf("warmup failed: %v", err)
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

func runNatsPubSubThroughput(cfg BenchConfig, pf *PayloadFactory, url string) ScenarioResult {
	res := ScenarioResult{
		Target:       "nats",
		Scenario:     "pubsub-throughput",
		Durability:   "core-memory",
		Concurrency:  1,
		BatchSize:    1,
		WarmupMsgs:   cfg.WarmupPubSubThr,
		Messages:     cfg.CountPubSubThr,
		Operations:   cfg.CountPubSubThr,
		PayloadBytes: pf.SampleBytes(),
	}
	ncPub, err := nats.Connect(url)
	if err != nil {
		res.Error = err.Error()
		return res
	}
	defer ncPub.Close()

	ncSub, err := nats.Connect(url)
	if err != nil {
		res.Error = err.Error()
		return res
	}
	defer ncSub.Close()

	subj := fmt.Sprintf("bench.%s.psthr", cfg.RunID)
	var phase atomic.Int32
	var warmRecv atomic.Int64
	var timedRecv atomic.Int64
	var verifyErr atomic.Value
	warmDone := make(chan struct{})
	timedDone := make(chan struct{})
	var warmOnce sync.Once
	var timedOnce sync.Once

	sub, err := ncSub.Subscribe(subj, func(m *nats.Msg) {
		p := phase.Load()
		if p == 0 {
			if warmRecv.Add(1) >= int64(cfg.WarmupPubSubThr) {
				warmOnce.Do(func() { close(warmDone) })
			}
			return
		}
		n := timedRecv.Add(1)
		if err := pf.VerifyPayloadBytes(m.Data, uint64(n)); err != nil {
			verifyErr.CompareAndSwap(nil, err)
		}
		if n >= int64(cfg.CountPubSubThr) {
			timedOnce.Do(func() { close(timedDone) })
		}
	})
	if err != nil {
		res.Error = err.Error()
		return res
	}
	defer func() { _ = sub.Unsubscribe() }()
	_ = sub.SetPendingLimits(-1, -1)
	if err := ncSub.FlushTimeout(cfg.RequestTimeout); err != nil {
		res.Error = err.Error()
		return res
	}

	if cfg.WarmupPubSubThr == 0 {
		warmOnce.Do(func() { close(warmDone) })
	}
	for i := 0; i < cfg.WarmupPubSubThr; i++ {
		if err := ncPub.Publish(subj, pf.BuildBytes(uint64(i+1))); err != nil {
			res.Error = err.Error()
			return res
		}
	}
	if err := ncPub.FlushTimeout(cfg.RequestTimeout); err != nil {
		res.Error = err.Error()
		return res
	}
	select {
	case <-warmDone:
	case <-time.After(cfg.PubSubTimeout):
		res.Error = fmt.Sprintf("warmup timeout: received %d/%d", warmRecv.Load(), cfg.WarmupPubSubThr)
		return res
	}

	payloads := make([][]byte, cfg.CountPubSubThr)
	for i := 0; i < cfg.CountPubSubThr; i++ {
		payloads[i] = pf.BuildBytes(uint64(i + 1))
	}

	phase.Store(1)
	start := time.Now()
	for i := 0; i < cfg.CountPubSubThr; i++ {
		if err := ncPub.Publish(subj, payloads[i]); err != nil {
			res.Error = err.Error()
			return res
		}
	}
	if err := ncPub.FlushTimeout(cfg.RequestTimeout); err != nil {
		res.Error = err.Error()
		return res
	}
	select {
	case <-timedDone:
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
