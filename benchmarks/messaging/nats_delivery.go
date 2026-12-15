package main

import (
	"bytes"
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
		Durable:       fmt.Sprintf("c_%s", cfg.RunID),
		Replicas:      cfg.NatsReplicas,
		AckPolicy:     jetstream.AckExplicitPolicy,
		DeliverPolicy: jetstream.DeliverAllPolicy,
		ReplayPolicy:  jetstream.ReplayInstantPolicy,
		AckWait:       30 * time.Second,
		MaxDeliver:    -1,
		MaxAckPending: 10_000,
	})
	if err != nil {
		res.Error = err.Error()
		return res
	}
	if cfg.MatchLeaders {
		if err := placeNativeLeaders(cfg, nc, stream, cons); err != nil {
			res.Error = fmt.Sprintf("match TerraScale leaders: %v", err)
			return res
		}
	}

	cycle := func(seq uint64) (cyclePhases, error) {
		var phases cyclePhases
		t0 := time.Now()
		pctx, cancel := context.WithTimeout(ctx, cfg.RequestTimeout)
		ack, err := js.Publish(pctx, subj, pf.BuildBytes(seq))
		cancel()
		if err != nil {
			return phases, err
		}
		if ack.Sequence == 0 {
			return phases, errors.New("empty ack sequence")
		}
		t1 := time.Now()
		batch, err := cons.Fetch(1, jetstream.FetchMaxWait(cfg.RequestTimeout))
		if err != nil {
			return phases, err
		}
		var got jetstream.Msg
		for msg := range batch.Messages() {
			got = msg
		}
		if batch.Error() != nil {
			return phases, batch.Error()
		}
		if got == nil {
			return phases, errors.New("fetch returned 0 messages")
		}
		meta, err := got.Metadata()
		if err != nil {
			return phases, err
		}
		if meta.Sequence.Stream != ack.Sequence || meta.NumDelivered != 1 {
			return phases, fmt.Errorf("received stream seq %d delivery %d, expected seq %d delivery 1", meta.Sequence.Stream, meta.NumDelivered, ack.Sequence)
		}
		if err := pf.VerifyPayloadBytes(got.Data(), seq); err != nil {
			return phases, err
		}
		t2 := time.Now()
		actx, acancel := context.WithTimeout(ctx, cfg.RequestTimeout)
		err = got.DoubleAck(actx)
		acancel()
		if err != nil {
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
	res.PhasesMs = phaseStats([3]string{"publish: JetStream PubAck, after quorum write when replicated", "fetch: pull 1 from durable consumer", "ack: JetStream double ack"}, phases)

	total := uint64(cfg.WarmupE2E + cfg.CountE2E)
	info, err := stream.Info(ctx)
	for deadline := time.Now().Add(cfg.RequestTimeout); err == nil && info.State.Msgs != 0 && time.Now().Before(deadline); {
		time.Sleep(20 * time.Millisecond)
		info, err = stream.Info(ctx)
	}
	if err == nil {
		err = cfg.checkReplication(info.Config.Replicas, info.Cluster)
	}
	if err == nil && (info.Config.Retention != jetstream.WorkQueuePolicy || info.Config.Storage != jetstream.FileStorage) {
		err = errors.New("expected a file-backed work queue")
	}
	if err == nil && (info.State.LastSeq != total || info.State.Msgs != 0) {
		err = fmt.Errorf("published=%d stored=%d, expected published=%d stored=0", info.State.LastSeq, info.State.Msgs, total)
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
	} else if cinfo.NumAckPending != 0 || cinfo.NumPending != 0 || cinfo.AckFloor.Stream != total {
		res.Verified = false
		res.VerifyDetail = fmt.Sprintf("ackPending=%d pending=%d ackFloor=%d expected 0, 0, %d", cinfo.NumAckPending, cinfo.NumPending, cinfo.AckFloor.Stream, total)
	} else {
		res.Verified = true
		res.VerifyDetail = fmt.Sprintf("acked=%d ackPending=0 stored=0 payload verified", total)
	}
	if res.Verified && cfg.MatchLeaders {
		if err := checkAllLeaders(cfg, stream, cons); err != nil {
			res.Verified = false
			res.VerifyDetail = fmt.Sprintf("leader placement changed: %v", err)
		} else {
			res.VerifyDetail += fmt.Sprintf(", R%d %s matched TerraScale's queue via preferred-server stepdown", cfg.NatsReplicas, cfg.Leaders)
		}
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
	ncPub, ncSub, err := connectNatsPubSub(cfg, url, "pslat")
	if err != nil {
		res.Error = err.Error()
		return res
	}
	defer ncPub.Close()
	defer ncSub.Close()

	subj := fmt.Sprintf("bench.%s.pslat", cfg.RunID)
	recvCh := make(chan []byte, 4)
	ready := make(chan struct{})
	var readyOnce atomic.Bool
	var received atomic.Int64
	sub, err := ncSub.Subscribe(subj, func(m *nats.Msg) {
		if cfg.CrossRegion && bytes.Equal(m.Data, natsProbe) {
			signalOnce(&readyOnce, ready)
			return
		}
		received.Add(1)
		cp := make([]byte, len(m.Data))
		copy(cp, m.Data)
		recvCh <- cp
	})
	if err != nil {
		res.Error = err.Error()
		return res
	}
	defer func() { _ = sub.Unsubscribe() }()
	if cfg.CrossRegion {
		_ = sub.SetPendingLimits(-1, -1)
	}
	if err := ncSub.FlushTimeout(cfg.RequestTimeout); err != nil {
		res.Error = err.Error()
		return res
	}
	if cfg.CrossRegion {
		if err := awaitNatsInterest(cfg, ncPub, subj, ready); err != nil {
			res.Error = err.Error()
			return res
		}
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
	if cfg.CrossRegion {
		total := int64(cfg.WarmupPubSubLat + cfg.CountPubSubLat)
		err := checkCrossRegionLatency(cfg, samples)
		if err == nil {
			err = checkNoExtra(cfg, "messages", received.Load, total)
		}
		if err == nil {
			err = checkNatsRoute(ncPub, ncSub)
		}
		if err != nil {
			res.Verified = false
			res.VerifyDetail = err.Error()
		} else {
			res.VerifyDetail = fmt.Sprintf("delivered=%d/%d in order, no extras, every sample above the %s one-way floor, %s", total, total, cfg.oneWayFloor(), natsRouteLabel(ncPub, ncSub))
		}
	}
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
	ncPub, ncSub, err := connectNatsPubSub(cfg, url, "psthr")
	if err != nil {
		res.Error = err.Error()
		return res
	}
	defer ncPub.Close()
	defer ncSub.Close()

	subj := fmt.Sprintf("bench.%s.psthr", cfg.RunID)
	var phase atomic.Int32
	var warmRecv atomic.Int64
	var timedRecv atomic.Int64
	var verifyErr atomic.Value
	warmDone := make(chan struct{})
	timedDone := make(chan struct{})
	ready := make(chan struct{})
	var readyOnce atomic.Bool
	var warmOnce sync.Once
	var timedOnce sync.Once

	sub, err := ncSub.Subscribe(subj, func(m *nats.Msg) {
		if cfg.CrossRegion && bytes.Equal(m.Data, natsProbe) {
			signalOnce(&readyOnce, ready)
			return
		}
		p := phase.Load()
		if p == 0 {
			n := warmRecv.Add(1)
			if cfg.CrossRegion {
				if err := pf.VerifyPayloadBytes(m.Data, uint64(n)); err != nil {
					verifyErr.CompareAndSwap(nil, fmt.Errorf("warmup: %w", err))
				}
			}
			if n >= int64(cfg.WarmupPubSubThr) {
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
	if cfg.CrossRegion {
		if err := awaitNatsInterest(cfg, ncPub, subj, ready); err != nil {
			res.Error = err.Error()
			return res
		}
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
	if res.Verified && cfg.CrossRegion {
		err := checkNoExtra(cfg, "timed messages", timedRecv.Load, int64(cfg.CountPubSubThr))
		if err == nil && warmRecv.Load() != int64(cfg.WarmupPubSubThr) {
			err = fmt.Errorf("warmup: received %d, expected exactly %d", warmRecv.Load(), cfg.WarmupPubSubThr)
		}
		if err == nil && elapsed < cfg.oneWayFloor() {
			err = fmt.Errorf("finished in %s, below the %s one-way floor", elapsed, cfg.oneWayFloor())
		}
		if err == nil {
			err = checkNatsRoute(ncPub, ncSub)
		}
		if err != nil {
			res.Verified = false
			res.VerifyDetail = err.Error()
		} else {
			res.VerifyDetail = fmt.Sprintf("delivered=%d+%d warmup, every sequence in order, no extras, %s", cfg.CountPubSubThr, cfg.WarmupPubSubThr, natsRouteLabel(ncPub, ncSub))
		}
	}
	return FinalizeResult(res, nil, elapsed)
}
