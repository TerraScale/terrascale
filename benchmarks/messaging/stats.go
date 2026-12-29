package main

import (
	"bytes"
	"encoding/json"
	"fmt"
	"math"
	"slices"
	"strconv"
	"strings"
	"sync"
	"time"
)

type BenchPayload struct {
	Seq  uint64 `json:"seq"`
	Kind string `json:"kind"`
	Pad  string `json:"pad"`
}

type LatencyStats struct {
	Min  float64 `json:"minMs"`
	Mean float64 `json:"meanMs"`
	P50  float64 `json:"p50Ms"`
	P95  float64 `json:"p95Ms"`
	P99  float64 `json:"p99Ms"`
	P999 float64 `json:"p999Ms"`
	Max  float64 `json:"maxMs"`
}

type ScenarioResult struct {
	Target          string       `json:"target"`
	Scenario        string       `json:"scenario"`
	Durability      string       `json:"durability"`
	Concurrency     int          `json:"concurrency"`
	BatchSize       int          `json:"batchSize"`
	WarmupMsgs      int          `json:"warmupMessages"`
	Messages        int          `json:"messages"`
	Operations      int          `json:"operations"`
	PayloadBytes    int          `json:"payloadBytes"`
	ElapsedMs       float64      `json:"elapsedMs"`
	MsgsPerSec      float64      `json:"msgsPerSec"`
	OpsPerSec       float64      `json:"opsPerSec"`
	PayloadMBPerSec float64      `json:"payloadMBPerSec"`
	LatencyMs       LatencyStats `json:"latencyMs,omitzero"`
	PhasesMs        []PhaseStat  `json:"phasesMs,omitempty"`
	Verified        bool         `json:"verified"`
	VerifyDetail    string       `json:"verifyDetail"`
	Error           string       `json:"error,omitempty"`
}

type BenchConfig struct {
	Target            string
	Scenarios         map[string]bool
	PayloadBytes      int
	BatchSize         int
	Concurrency       int
	BatchConcurrency  int
	WarmupSingle      int
	CountSingle       int
	WarmupConc        int
	CountConc         int
	WarmupBatches     int
	CountBatches      int
	WarmupBatchesConc int
	CountBatchesConc  int
	WarmupE2E         int
	CountE2E          int
	WarmupPubSubLat   int
	CountPubSubLat    int
	WarmupPubSubThr   int
	CountPubSubThr    int
	SDKBatchSize      int
	NatsURL           string
	NatsReplicas      int
	VerifyDispatch    bool
	NatsServerBin     string
	NatsStoreDir      string
	NatsSyncAlways    bool
	TSBaseURL         string
	TSAPIKey          string
	HTTPCompression   bool
	RequestTimeout    time.Duration
	PubSubTimeout     time.Duration
	JSONOut           string
	RunID             string
	MatchLeaders      bool
	RouteRTTMs        int
	CrossRegion       bool
	TSSubBaseURL      string
	NatsSubURL        string
	Leaders           *leaderPlacement
}

type PhaseStat struct {
	Phase string  `json:"phase"`
	P50   float64 `json:"p50Ms"`
	P95   float64 `json:"p95Ms"`
	P99   float64 `json:"p99Ms"`
}

type cyclePhases [3]time.Duration

func phaseStats(names [3]string, samples []cyclePhases) []PhaseStat {
	out := make([]PhaseStat, len(names))
	for p, name := range names {
		ns := make([]int64, len(samples))
		for i, s := range samples {
			ns[i] = s[p].Nanoseconds()
		}
		stats := ComputeLatencyStats(ns)
		out[p] = PhaseStat{Phase: name, P50: stats.P50, P95: stats.P95, P99: stats.P99}
	}
	return out
}

type PayloadFactory struct {
	pad         string
	sampleBytes int
}

func NewPayloadFactory(targetBytes int) *PayloadFactory {
	base := BenchPayload{
		Seq:  0,
		Kind: "order.created",
		Pad:  "",
	}
	raw, _ := json.Marshal(base)
	padLen := targetBytes - len(raw)
	const alphabet = "abcdefghijklmnopqrstuvwxyz0123456789"
	var sb strings.Builder
	sb.Grow(padLen)
	for i := 0; i < padLen; i++ {
		sb.WriteByte(alphabet[i%len(alphabet)])
	}
	pad := sb.String()
	base.Pad = pad
	sample, _ := json.Marshal(base)
	return &PayloadFactory{
		pad:         pad,
		sampleBytes: len(sample),
	}
}

func (f *PayloadFactory) SampleBytes() int {
	return f.sampleBytes
}

func (f *PayloadFactory) Pad(seq uint64) string {
	return f.pad[:len(f.pad)+1-len(strconv.FormatUint(seq, 10))]
}

func (f *PayloadFactory) BuildBytes(seq uint64) []byte {
	p := BenchPayload{
		Seq:  seq,
		Kind: "order.created",
		Pad:  f.Pad(seq),
	}
	b, _ := json.Marshal(p)
	return b
}

func (f *PayloadFactory) VerifyPayloadBytes(raw []byte, expectedSeq uint64) error {
	var p BenchPayload
	if err := json.Unmarshal(raw, &p); err != nil {
		return fmt.Errorf("invalid payload json: %w", err)
	}
	return f.verifyPayload(p, expectedSeq)
}

func (f *PayloadFactory) verifyPayload(p BenchPayload, expectedSeq uint64) error {
	if p.Seq != expectedSeq {
		return fmt.Errorf("seq mismatch: got %d want %d", p.Seq, expectedSeq)
	}
	if p.Kind != "order.created" {
		return fmt.Errorf("kind mismatch: got %q", p.Kind)
	}
	if p.Pad != f.Pad(p.Seq) {
		return fmt.Errorf("pad mismatch: got len %d want len %d", len(p.Pad), len(f.Pad(p.Seq)))
	}
	return nil
}

func (f *PayloadFactory) VerifyPayloadAny(raw json.RawMessage, expectedSeq uint64) error {
	trimmed := bytes.TrimSpace(raw)
	return f.VerifyPayloadBytes(trimmed, expectedSeq)
}

func ComputeLatencyStats(samplesNs []int64) LatencyStats {
	if len(samplesNs) == 0 {
		return LatencyStats{}
	}
	sorted := slices.Clone(samplesNs)
	slices.Sort(sorted)
	var sum float64
	for _, v := range sorted {
		sum += float64(v)
	}
	toMs := func(ns int64) float64 {
		return float64(ns) / 1e6
	}
	pct := func(p float64) float64 {
		idx := int(math.Ceil(p*float64(len(sorted)))) - 1
		if idx < 0 {
			idx = 0
		}
		if idx >= len(sorted) {
			idx = len(sorted) - 1
		}
		return toMs(sorted[idx])
	}
	return LatencyStats{
		Min:  toMs(sorted[0]),
		Mean: (sum / float64(len(sorted))) / 1e6,
		P50:  pct(0.50),
		P95:  pct(0.95),
		P99:  pct(0.99),
		P999: pct(0.999),
		Max:  toMs(sorted[len(sorted)-1]),
	}
}

func FinalizeResult(res ScenarioResult, samplesNs []int64, elapsed time.Duration) ScenarioResult {
	sec := elapsed.Seconds()
	res.ElapsedMs = sec * 1000.0
	if sec > 0 {
		res.MsgsPerSec = float64(res.Messages) / sec
		res.OpsPerSec = float64(res.Operations) / sec
		res.PayloadMBPerSec = (float64(res.Messages) * float64(res.PayloadBytes)) / (1024.0 * 1024.0) / sec
	}
	res.LatencyMs = ComputeLatencyStats(samplesNs)
	return res
}

type firstFailure struct {
	once sync.Once
	err  error
}

func (failure *firstFailure) Store(err error) {
	failure.once.Do(func() { failure.err = err })
}

func (failure *firstFailure) Load() error {
	return failure.err
}
