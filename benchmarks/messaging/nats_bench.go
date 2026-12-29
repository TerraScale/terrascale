package main

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"net"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"sync"

	"syscall"
	"time"

	"github.com/nats-io/nats.go"
	"github.com/nats-io/nats.go/jetstream"
)

type ManagedNats struct {
	URL       string
	Version   string
	StoreDir  string
	cmd       *exec.Cmd
	tempDir   string
	stderrBuf bytes.Buffer
}

func StartManagedNats(cfg BenchConfig) (*ManagedNats, error) {
	if cfg.NatsURL != "" {
		nc, err := nats.Connect(cfg.NatsURL, nats.Timeout(cfg.RequestTimeout))
		if err != nil {
			return nil, fmt.Errorf("connect to external NATS: %w", err)
		}
		defer nc.Close()
		return &ManagedNats{
			URL:      cfg.NatsURL,
			Version:  nc.ConnectedServerVersion(),
			StoreDir: "external",
		}, nil
	}

	bin := cfg.NatsServerBin
	if bin == "" {
		bin = "nats-server"
	}
	verOut, err := exec.Command(bin, "-v").CombinedOutput()
	if err != nil {
		return nil, fmt.Errorf("nats-server version check failed: %w (%s)", err, strings.TrimSpace(string(verOut)))
	}
	version := strings.TrimSpace(string(verOut))

	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		return nil, fmt.Errorf("allocate port: %w", err)
	}
	port := ln.Addr().(*net.TCPAddr).Port
	_ = ln.Close()

	baseDir := cfg.NatsStoreDir
	if baseDir != "" {
		if err := os.MkdirAll(baseDir, 0o755); err != nil {
			return nil, fmt.Errorf("mkdir nats store dir: %w", err)
		}
	}
	tempDir, err := os.MkdirTemp(baseDir, "ts-nats-bench-*")
	if err != nil {
		return nil, fmt.Errorf("mkdirtemp: %w", err)
	}
	storeDir := filepath.Join(tempDir, "js")
	confPath := filepath.Join(tempDir, "nats.conf")

	var conf strings.Builder
	fmt.Fprintf(&conf, "host: 127.0.0.1\nport: %d\nmax_payload: 8MB\njetstream {\n  store_dir: %q\n", port, storeDir)
	if cfg.NatsSyncAlways {
		conf.WriteString("  sync_interval: \"always\"\n")
	}
	conf.WriteString("}\n")
	if err := os.WriteFile(confPath, []byte(conf.String()), 0o600); err != nil {
		_ = os.RemoveAll(tempDir)
		return nil, fmt.Errorf("write nats.conf: %w", err)
	}

	m := &ManagedNats{
		URL:      fmt.Sprintf("nats://127.0.0.1:%d", port),
		Version:  version,
		StoreDir: storeDir,
		tempDir:  tempDir,
	}
	m.cmd = exec.Command(bin, "-c", confPath)
	m.cmd.Stderr = &m.stderrBuf
	m.cmd.Stdout = &m.stderrBuf
	if err := m.cmd.Start(); err != nil {
		_ = os.RemoveAll(tempDir)
		return nil, fmt.Errorf("start nats-server: %w", err)
	}

	deadline := time.Now().Add(10 * time.Second)
	for time.Now().Before(deadline) {
		nc, cerr := nats.Connect(m.URL, nats.Timeout(500*time.Millisecond))
		if cerr == nil {
			js, jerr := jetstream.New(nc)
			if jerr == nil {
				ctx, cancel := context.WithTimeout(context.Background(), 2*time.Second)
				_, aerr := js.AccountInfo(ctx)
				cancel()
				nc.Close()
				if aerr == nil {
					return m, nil
				}
			} else {
				nc.Close()
			}
		}
		time.Sleep(50 * time.Millisecond)
	}

	m.Stop()
	return nil, fmt.Errorf("nats-server did not become ready: %s", strings.TrimSpace(m.stderrBuf.String()))
}

func (m *ManagedNats) Stop() {
	if m.cmd != nil && m.cmd.Process != nil {
		_ = m.cmd.Process.Signal(syscall.SIGTERM)
		done := make(chan error, 1)
		go func() {
			done <- m.cmd.Wait()
		}()
		select {
		case <-done:
		case <-time.After(3 * time.Second):
			_ = m.cmd.Process.Kill()
			<-done
		}
	}
	if m.tempDir != "" {
		_ = os.RemoveAll(m.tempDir)
	}
}

func natsDurabilityLabel(cfg BenchConfig) string {
	if cfg.NatsURL != "" {
		return fmt.Sprintf("js-file(R%d,sync=external)", cfg.NatsReplicas)
	}
	if cfg.NatsSyncAlways {
		return "js-file(sync=always)"
	}
	return "js-file(sync=default)"
}

func RunNatsSuite(cfg BenchConfig, pf *PayloadFactory, managed *ManagedNats) []ScenarioResult {
	var results []ScenarioResult
	ordered := []struct {
		name string
		fn   func(BenchConfig, *PayloadFactory, string) ScenarioResult
	}{
		{"durable-single-seq", runNatsDurableSingleSeq},
		{"durable-single-conc", runNatsDurableSingleConc},
		{"durable-batch-seq", runNatsDurableBatchSeq},
		{"durable-batch-conc", runNatsDurableBatchConc},
		{"durable-e2e-roundtrip", runNatsDurableE2E},
		{"pubsub-latency", runNatsPubSubLatency},
		{"pubsub-throughput", runNatsPubSubThroughput},
	}
	for _, sc := range ordered {
		if !cfg.Scenarios[sc.name] {
			continue
		}
		results = append(results, sc.fn(cfg, pf, managed.URL))
	}
	return results
}

func (cfg BenchConfig) createBenchStream(ctx context.Context, js jetstream.JetStream, streamName, subject string) (jetstream.Stream, error) {
	return js.CreateStream(ctx, jetstream.StreamConfig{
		Name:      streamName,
		Subjects:  []string{subject},
		Storage:   jetstream.FileStorage,
		Retention: jetstream.WorkQueuePolicy,
		Replicas:  cfg.NatsReplicas,
		MaxMsgs:   -1,
		MaxBytes:  -1,
	})
}

func (cfg BenchConfig) checkReplication(count int, cluster *jetstream.ClusterInfo) error {
	if count != cfg.NatsReplicas {
		return fmt.Errorf("JetStream configured %d replicas, requested %d", count, cfg.NatsReplicas)
	}
	if count == 1 {
		return nil
	}
	if cluster == nil || cluster.Leader == "" || len(cluster.Replicas) != count-1 {
		return fmt.Errorf("JetStream did not report a leader and %d followers", count-1)
	}
	for _, peer := range cluster.Replicas {
		if peer == nil || peer.Offline {
			return errors.New("JetStream reported an unavailable replica")
		}
	}
	return nil
}

func (cfg BenchConfig) verifyJetStreamRange(ctx context.Context, stream jetstream.Stream, pf *PayloadFactory, expectedCount uint64, firstExpectedSeq uint64, lastExpectedSeq uint64, checkExactSeq bool) (bool, string) {
	info, err := stream.Info(ctx)
	if err != nil {
		return false, fmt.Sprintf("stream info failed: %v", err)
	}
	if err := cfg.checkReplication(info.Config.Replicas, info.Cluster); err != nil {
		return false, err.Error()
	}
	if info.State.Msgs != expectedCount {
		return false, fmt.Sprintf("msg count mismatch: stored=%d expected=%d", info.State.Msgs, expectedCount)
	}
	if expectedCount == 0 {
		return true, "stored=0"
	}
	firstMsg, err := stream.GetMsg(ctx, info.State.FirstSeq)
	if err != nil {
		return false, fmt.Sprintf("get first msg seq=%d failed: %v", info.State.FirstSeq, err)
	}
	lastMsg, err := stream.GetMsg(ctx, info.State.LastSeq)
	if err != nil {
		return false, fmt.Sprintf("get last msg seq=%d failed: %v", info.State.LastSeq, err)
	}
	if checkExactSeq {
		if err := pf.VerifyPayloadBytes(firstMsg.Data, firstExpectedSeq); err != nil {
			return false, fmt.Sprintf("first payload verify failed: %v", err)
		}
		if err := pf.VerifyPayloadBytes(lastMsg.Data, lastExpectedSeq); err != nil {
			return false, fmt.Sprintf("last payload verify failed: %v", err)
		}
	} else {
		var p1, p2 BenchPayload
		if err := json.Unmarshal(firstMsg.Data, &p1); err != nil || p1.Pad != pf.Pad(p1.Seq) || p1.Seq < 1 || p1.Seq > expectedCount || p1.Kind != "order.created" {
			return false, "first payload integrity mismatch"
		}
		if err := json.Unmarshal(lastMsg.Data, &p2); err != nil || p2.Pad != pf.Pad(p2.Seq) || p2.Seq < 1 || p2.Seq > expectedCount || p2.Kind != "order.created" {
			return false, "last payload integrity mismatch"
		}
	}
	return true, fmt.Sprintf("stored=%d first+last verified", info.State.Msgs)
}

func runNatsDurableSingleSeq(cfg BenchConfig, pf *PayloadFactory, url string) ScenarioResult {
	res := ScenarioResult{
		Target:       "nats",
		Scenario:     "durable-single-seq",
		Durability:   natsDurabilityLabel(cfg),
		Concurrency:  1,
		BatchSize:    1,
		WarmupMsgs:   cfg.WarmupSingle,
		Messages:     cfg.CountSingle,
		Operations:   cfg.CountSingle,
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
	streamName := fmt.Sprintf("BENCH_SS_%s", cfg.RunID)
	subj := fmt.Sprintf("bench.%s.ss", cfg.RunID)
	stream, err := cfg.createBenchStream(ctx, js, streamName, subj)
	if err != nil {
		res.Error = err.Error()
		return res
	}
	defer func() { _ = js.DeleteStream(context.Background(), streamName) }()

	for i := 0; i < cfg.WarmupSingle; i++ {
		pctx, cancel := context.WithTimeout(ctx, cfg.RequestTimeout)
		_, err := js.Publish(pctx, subj, pf.BuildBytes(uint64(i+1)))
		cancel()
		if err != nil {
			res.Error = fmt.Sprintf("warmup failed at %d: %v", i, err)
			return res
		}
	}

	samples := make([]int64, cfg.CountSingle)
	start := time.Now()
	for i := 0; i < cfg.CountSingle; i++ {
		payload := pf.BuildBytes(uint64(cfg.WarmupSingle + i + 1))
		t0 := time.Now()
		pctx, cancel := context.WithTimeout(ctx, cfg.RequestTimeout)
		ack, err := js.Publish(pctx, subj, payload)
		cancel()
		samples[i] = time.Since(t0).Nanoseconds()
		if err != nil {
			res.Error = fmt.Sprintf("publish failed at %d: %v", i, err)
			return res
		}
		if ack.Sequence == 0 {
			res.Error = fmt.Sprintf("empty ack sequence at %d", i)
			return res
		}
	}
	elapsed := time.Since(start)

	ok, detail := cfg.verifyJetStreamRange(ctx, stream, pf, uint64(res.Messages+res.WarmupMsgs), 1, uint64(res.Messages+res.WarmupMsgs), true)
	res.Verified = ok
	res.VerifyDetail = detail
	return FinalizeResult(res, samples, elapsed)
}

func runNatsDurableSingleConc(cfg BenchConfig, pf *PayloadFactory, url string) ScenarioResult {
	workers := cfg.Concurrency
	if workers < 1 {
		workers = 1
	}
	totalMsgs := cfg.CountConc

	res := ScenarioResult{
		Target:       "nats",
		Scenario:     "durable-single-conc",
		Durability:   natsDurabilityLabel(cfg),
		Concurrency:  workers,
		BatchSize:    1,
		WarmupMsgs:   cfg.WarmupConc,
		Messages:     totalMsgs,
		Operations:   totalMsgs,
		PayloadBytes: pf.SampleBytes(),
	}

	adminNC, err := nats.Connect(url)
	if err != nil {
		res.Error = err.Error()
		return res
	}
	defer adminNC.Close()
	adminJS, err := jetstream.New(adminNC)
	if err != nil {
		res.Error = err.Error()
		return res
	}

	ctx := context.Background()
	streamName := fmt.Sprintf("BENCH_SC_%s", cfg.RunID)
	subj := fmt.Sprintf("bench.%s.sc", cfg.RunID)
	stream, err := cfg.createBenchStream(ctx, adminJS, streamName, subj)
	if err != nil {
		res.Error = err.Error()
		return res
	}
	defer func() { _ = adminJS.DeleteStream(context.Background(), streamName) }()

	conns := make([]*nats.Conn, workers)
	jss := make([]jetstream.JetStream, workers)
	for w := 0; w < workers; w++ {
		c, cerr := nats.Connect(url)
		if cerr != nil {
			for k := 0; k < w; k++ {
				conns[k].Close()
			}
			res.Error = cerr.Error()
			return res
		}
		j, jerr := jetstream.New(c)
		if jerr != nil {
			c.Close()
			for k := 0; k < w; k++ {
				conns[k].Close()
			}
			res.Error = jerr.Error()
			return res
		}
		conns[w] = c
		jss[w] = j
	}
	defer func() {
		for _, c := range conns {
			c.Close()
		}
	}()

	var warmErr firstFailure
	var warmWG sync.WaitGroup
	for w := 0; w < workers; w++ {
		warmWG.Add(1)
		go func(idx int) {
			defer warmWG.Done()
			for i := idx; i < cfg.WarmupConc; i += workers {
				pctx, cancel := context.WithTimeout(ctx, cfg.RequestTimeout)
				_, err := jss[idx].Publish(pctx, subj, pf.BuildBytes(uint64(i+1)))
				cancel()
				if err != nil {
					warmErr.Store(err)
					return
				}
			}
		}(w)
	}
	warmWG.Wait()
	if v := warmErr.Load(); v != nil {
		res.Error = fmt.Sprintf("warmup failed: %v", v)
		return res
	}

	samples := make([]int64, totalMsgs)
	var firstErr firstFailure
	var wg sync.WaitGroup
	start := time.Now()
	for w := 0; w < workers; w++ {
		wg.Add(1)
		go func(idx int) {
			defer wg.Done()
			for i := idx; i < totalMsgs; i += workers {
				seq := uint64(cfg.WarmupConc + i + 1)
				payload := pf.BuildBytes(seq)
				t0 := time.Now()
				pctx, cancel := context.WithTimeout(ctx, cfg.RequestTimeout)
				ack, err := jss[idx].Publish(pctx, subj, payload)
				cancel()
				samples[i] = time.Since(t0).Nanoseconds()
				if err != nil {
					firstErr.Store(err)
					return
				}
				if ack.Sequence == 0 {
					firstErr.Store(errors.New("empty ack sequence"))
					return
				}
			}
		}(w)
	}
	wg.Wait()
	elapsed := time.Since(start)
	if v := firstErr.Load(); v != nil {
		res.Error = v.Error()
		return res
	}

	ok, detail := cfg.verifyJetStreamRange(ctx, stream, pf, uint64(res.Messages+res.WarmupMsgs), 1, uint64(res.Messages+res.WarmupMsgs), false)
	res.Verified = ok
	res.VerifyDetail = detail
	return FinalizeResult(res, samples, elapsed)
}

func publishNatsBatch(js jetstream.JetStream, subj string, pf *PayloadFactory, startSeq uint64, batchSize int, timeout time.Duration) error {
	futures := make([]jetstream.PubAckFuture, batchSize)
	for i := 0; i < batchSize; i++ {
		f, err := js.PublishAsync(subj, pf.BuildBytes(startSeq+uint64(i)))
		if err != nil {
			return err
		}
		futures[i] = f
	}
	timer := time.NewTimer(timeout)
	defer timer.Stop()
	for _, f := range futures {
		select {
		case ack := <-f.Ok():
			if ack == nil || ack.Sequence == 0 {
				return errors.New("empty async ack")
			}
		case err := <-f.Err():
			return err
		case <-timer.C:
			return errors.New("timed out waiting for jetstream batch acks")
		}
	}
	return nil
}

func runNatsDurableBatchSeq(cfg BenchConfig, pf *PayloadFactory, url string) ScenarioResult {
	totalMsgs := cfg.CountBatches * cfg.BatchSize
	res := ScenarioResult{
		Target:       "nats",
		Scenario:     "durable-batch-seq",
		Durability:   natsDurabilityLabel(cfg),
		Concurrency:  1,
		BatchSize:    cfg.BatchSize,
		WarmupMsgs:   cfg.WarmupBatches * cfg.BatchSize,
		Messages:     totalMsgs,
		Operations:   cfg.CountBatches,
		PayloadBytes: pf.SampleBytes(),
	}
	nc, err := nats.Connect(url)
	if err != nil {
		res.Error = err.Error()
		return res
	}
	defer nc.Close()

	js, err := jetstream.New(nc, jetstream.WithPublishAsyncMaxPending(cfg.BatchSize*4))
	if err != nil {
		res.Error = err.Error()
		return res
	}

	ctx := context.Background()
	streamName := fmt.Sprintf("BENCH_BS_%s", cfg.RunID)
	subj := fmt.Sprintf("bench.%s.bs", cfg.RunID)
	stream, err := cfg.createBenchStream(ctx, js, streamName, subj)
	if err != nil {
		res.Error = err.Error()
		return res
	}
	defer func() { _ = js.DeleteStream(context.Background(), streamName) }()

	for b := 0; b < cfg.WarmupBatches; b++ {
		if err := publishNatsBatch(js, subj, pf, uint64(b*cfg.BatchSize+1), cfg.BatchSize, cfg.RequestTimeout); err != nil {
			res.Error = fmt.Sprintf("warmup batch %d failed: %v", b, err)
			return res
		}
	}

	samples := make([]int64, cfg.CountBatches)
	start := time.Now()
	for b := 0; b < cfg.CountBatches; b++ {
		t0 := time.Now()
		if err := publishNatsBatch(js, subj, pf, uint64(res.WarmupMsgs+b*cfg.BatchSize+1), cfg.BatchSize, cfg.RequestTimeout); err != nil {
			res.Error = fmt.Sprintf("batch %d failed: %v", b, err)
			return res
		}
		samples[b] = time.Since(t0).Nanoseconds()
	}
	elapsed := time.Since(start)

	ok, detail := cfg.verifyJetStreamRange(ctx, stream, pf, uint64(res.Messages+res.WarmupMsgs), 1, uint64(res.Messages+res.WarmupMsgs), true)
	res.Verified = ok
	res.VerifyDetail = detail
	return FinalizeResult(res, samples, elapsed)
}

func runNatsDurableBatchConc(cfg BenchConfig, pf *PayloadFactory, url string) ScenarioResult {
	workers := cfg.BatchConcurrency
	if workers < 1 {
		workers = 1
	}
	totalBatches := cfg.CountBatchesConc
	totalMsgs := totalBatches * cfg.BatchSize

	res := ScenarioResult{
		Target:       "nats",
		Scenario:     "durable-batch-conc",
		Durability:   natsDurabilityLabel(cfg),
		Concurrency:  workers,
		BatchSize:    cfg.BatchSize,
		WarmupMsgs:   cfg.WarmupBatchesConc * cfg.BatchSize,
		Messages:     totalMsgs,
		Operations:   totalBatches,
		PayloadBytes: pf.SampleBytes(),
	}

	adminNC, err := nats.Connect(url)
	if err != nil {
		res.Error = err.Error()
		return res
	}
	defer adminNC.Close()
	adminJS, err := jetstream.New(adminNC)
	if err != nil {
		res.Error = err.Error()
		return res
	}

	ctx := context.Background()
	streamName := fmt.Sprintf("BENCH_BC_%s", cfg.RunID)
	subj := fmt.Sprintf("bench.%s.bc", cfg.RunID)
	stream, err := cfg.createBenchStream(ctx, adminJS, streamName, subj)
	if err != nil {
		res.Error = err.Error()
		return res
	}
	defer func() { _ = adminJS.DeleteStream(context.Background(), streamName) }()

	conns := make([]*nats.Conn, workers)
	jss := make([]jetstream.JetStream, workers)
	for w := 0; w < workers; w++ {
		c, cerr := nats.Connect(url)
		if cerr != nil {
			for k := 0; k < w; k++ {
				conns[k].Close()
			}
			res.Error = cerr.Error()
			return res
		}
		j, jerr := jetstream.New(c, jetstream.WithPublishAsyncMaxPending(cfg.BatchSize*4))
		if jerr != nil {
			c.Close()
			for k := 0; k < w; k++ {
				conns[k].Close()
			}
			res.Error = jerr.Error()
			return res
		}
		conns[w] = c
		jss[w] = j
	}
	defer func() {
		for _, c := range conns {
			c.Close()
		}
	}()

	var warmErr firstFailure
	var warmWG sync.WaitGroup
	for w := 0; w < workers; w++ {
		warmWG.Add(1)
		go func(idx int) {
			defer warmWG.Done()
			for b := idx; b < cfg.WarmupBatchesConc; b += workers {
				seq := uint64(b*cfg.BatchSize + 1)
				if err := publishNatsBatch(jss[idx], subj, pf, seq, cfg.BatchSize, cfg.RequestTimeout); err != nil {
					warmErr.Store(err)
					return
				}
			}
		}(w)
	}
	warmWG.Wait()
	if v := warmErr.Load(); v != nil {
		res.Error = fmt.Sprintf("warmup failed: %v", v)
		return res
	}

	samples := make([]int64, totalBatches)
	var firstErr firstFailure
	var wg sync.WaitGroup
	start := time.Now()
	for w := 0; w < workers; w++ {
		wg.Add(1)
		go func(idx int) {
			defer wg.Done()
			for b := idx; b < totalBatches; b += workers {
				seq := uint64(res.WarmupMsgs + b*cfg.BatchSize + 1)
				t0 := time.Now()
				if err := publishNatsBatch(jss[idx], subj, pf, seq, cfg.BatchSize, cfg.RequestTimeout); err != nil {
					firstErr.Store(err)
					return
				}
				samples[b] = time.Since(t0).Nanoseconds()
			}
		}(w)
	}
	wg.Wait()
	elapsed := time.Since(start)
	if v := firstErr.Load(); v != nil {
		res.Error = v.Error()
		return res
	}

	ok, detail := cfg.verifyJetStreamRange(ctx, stream, pf, uint64(res.Messages+res.WarmupMsgs), 1, uint64(res.Messages+res.WarmupMsgs), false)
	res.Verified = ok
	res.VerifyDetail = detail
	return FinalizeResult(res, samples, elapsed)
}
