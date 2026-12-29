package main

import (
	"bytes"
	"context"
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"os"
	"runtime"
	"runtime/pprof"
	"strconv"
	"strings"
	"syscall"
	"time"

	ts "github.com/TerraScale/terrascale/sdk/go"
)

type queuePayload struct {
	Seq string `json:"seq"`
	Tag string `json:"tag"`
	Pad string `json:"pad"`
}

type queueBenchResult struct {
	SDK              string   `json:"sdk"`
	Variant          string   `json:"variant"`
	Run              int      `json:"run"`
	Scenario         string   `json:"scenario"`
	PayloadBytes     int      `json:"payloadBytes"`
	Messages         int64    `json:"messages"`
	TotalMs          float64  `json:"totalMs"`
	MsgsPerSec       float64  `json:"msgsPerSec"`
	P50Ms            *float64 `json:"p50Ms"`
	P95Ms            *float64 `json:"p95Ms"`
	P99Ms            *float64 `json:"p99Ms"`
	CpuMs            float64  `json:"cpuMs"`
	CpuUsPerMsg      float64  `json:"cpuUsPerMsg"`
	AllocsPerMsg     float64  `json:"allocsPerMsg"`
	AllocBytesPerMsg float64  `json:"allocBytesPerMsg"`
	Verified         bool     `json:"verified"`
	Acknowledged     int64    `json:"acknowledged"`
	Error            string   `json:"error,omitempty"`
}

type queueBenchEnv struct {
	url       string
	apiKey    string
	projectID string
	database  string
	variant   string
	run       int
	secs      float64
	payloads  []int
	scenarios []string
	label     string
}

type cpuAllocSnap struct {
	cpuNs   int64
	mallocs uint64
	bytes   uint64
}

func takeSnap() cpuAllocSnap {
	var ru syscall.Rusage
	_ = syscall.Getrusage(syscall.RUSAGE_SELF, &ru)
	var ms runtime.MemStats
	runtime.ReadMemStats(&ms)
	cpuNs := (ru.Utime.Sec+ru.Stime.Sec)*1e9 + (ru.Utime.Usec+ru.Stime.Usec)*1e3
	return cpuAllocSnap{cpuNs: cpuNs, mallocs: ms.Mallocs, bytes: ms.TotalAlloc}
}

func diffSnap(a, b cpuAllocSnap, msgs int64) (cpuMs, cpuUs, allocs, allocBytes float64) {
	cpuMs = float64(b.cpuNs-a.cpuNs) / 1e6
	if msgs > 0 {
		cpuUs = float64(b.cpuNs-a.cpuNs) / 1e3 / float64(msgs)
		allocs = float64(b.mallocs-a.mallocs) / float64(msgs)
		allocBytes = float64(b.bytes-a.bytes) / float64(msgs)
	}
	return roundTo(cpuMs, 3), roundTo(cpuUs, 2), roundTo(allocs, 2), roundTo(allocBytes, 1)
}

func makeQueuePayload(seq int, tag string, targetBytes int) (queuePayload, string) {
	seqStr := fmt.Sprintf("%08d", seq)
	base := queuePayload{Seq: seqStr, Tag: tag, Pad: ""}
	raw, err := json.Marshal(base)
	if err != nil {
		fatal(err)
	}
	padLen := targetBytes - len(raw)
	if padLen < 0 {
		fatal(fmt.Errorf("target payload %d too small for base %d", targetBytes, len(raw)))
	}
	pad := strings.Repeat("x", padLen)
	base.Pad = pad
	return base, pad
}

func makePad(tag string, targetBytes int) string {
	base := queuePayload{Seq: "00000000", Tag: tag, Pad: ""}
	raw, err := json.Marshal(base)
	if err != nil {
		fatal(err)
	}
	padLen := targetBytes - len(raw)
	if padLen < 0 {
		fatal(fmt.Errorf("target payload %d too small for base %d", targetBytes, len(raw)))
	}
	return strings.Repeat("x", padLen)
}

func verifyPayload(p queuePayload, expectedTag, expectedPad string) (int, error) {
	if p.Tag != expectedTag {
		return -1, fmt.Errorf("tag mismatch: got %q want %q", p.Tag, expectedTag)
	}
	if len(p.Pad) != len(expectedPad) || p.Pad != expectedPad {
		return -1, fmt.Errorf("pad mismatch: got len %d want len %d", len(p.Pad), len(expectedPad))
	}
	idx, err := strconv.Atoi(p.Seq)
	if err != nil || idx < 0 {
		return -1, fmt.Errorf("bad seq %q: %v", p.Seq, err)
	}
	return idx, nil
}

type plainQueueClient struct {
	httpClient *http.Client
	baseURL    string
	authHeader string
}

func newPlainQueueClient(env *queueBenchEnv, queueName string) *plainQueueClient {
	prefix := strings.TrimRight(env.url, "/")
	if env.projectID != "" {
		prefix += "/projects/" + env.projectID
	}
	prefix += "/databases/" + env.database + "/queues/" + queueName
	return &plainQueueClient{
		httpClient: &http.Client{Transport: ts.NewHTTPTransport(), Timeout: 30 * time.Second},
		baseURL:    prefix,
		authHeader: "Bearer " + env.apiKey,
	}
}

type plainDelivery struct {
	ID      string       `json:"id"`
	Body    queuePayload `json:"body"`
	Attempt int          `json:"attempt"`
	Lease   string       `json:"lease"`
}

type plainReceiveResp struct {
	Messages []plainDelivery `json:"messages"`
}

type plainAckItem struct {
	ID    string `json:"id"`
	Lease string `json:"lease"`
}

type plainAckBatchResp struct {
	Acknowledged int      `json:"acknowledged"`
	Lost         []string `json:"lost"`
}

type plainStats struct {
	Ready        int64 `json:"ready"`
	Delayed      int64 `json:"delayed"`
	InFlight     int64 `json:"inFlight"`
	Dead         int64 `json:"dead"`
	Enqueued     int64 `json:"enqueued"`
	Acknowledged int64 `json:"acknowledged"`
}

func (c *plainQueueClient) postJSON(ctx context.Context, action string, body []byte, out any) error {
	req, err := http.NewRequestWithContext(ctx, http.MethodPost, c.baseURL+"/"+action, bytes.NewReader(body))
	if err != nil {
		return err
	}
	req.Header.Set("Authorization", c.authHeader)
	req.Header.Set("Content-Type", "application/json")
	req.Header.Set("Accept", "application/json")
	resp, err := c.httpClient.Do(req)
	if err != nil {
		return err
	}
	data, readErr := io.ReadAll(resp.Body)
	resp.Body.Close()
	if readErr != nil {
		return readErr
	}
	if resp.StatusCode < 200 || resp.StatusCode >= 300 {
		return fmt.Errorf("%s HTTP %d: %s", action, resp.StatusCode, string(data))
	}
	if out == nil {
		return nil
	}
	return json.Unmarshal(data, out)
}

func (c *plainQueueClient) stats(ctx context.Context) (plainStats, error) {
	var st plainStats
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, c.baseURL, nil)
	if err != nil {
		return st, err
	}
	req.Header.Set("Authorization", c.authHeader)
	req.Header.Set("Accept", "application/json")
	resp, err := c.httpClient.Do(req)
	if err != nil {
		return st, err
	}
	data, readErr := io.ReadAll(resp.Body)
	resp.Body.Close()
	if readErr != nil {
		return st, readErr
	}
	if resp.StatusCode != 200 {
		return st, fmt.Errorf("stats HTTP %d: %s", resp.StatusCode, string(data))
	}
	err = json.Unmarshal(data, &st)
	return st, err
}

func (c *plainQueueClient) send(ctx context.Context, p queuePayload) error {
	raw, err := json.Marshal(struct {
		Body queuePayload `json:"body"`
	}{Body: p})
	if err != nil {
		return err
	}
	var res struct {
		ID string `json:"id"`
	}
	return c.postJSON(ctx, "send", raw, &res)
}

func (c *plainQueueClient) sendBatch(ctx context.Context, payloads []queuePayload) error {
	type item struct {
		Body queuePayload `json:"body"`
	}
	items := make([]item, len(payloads))
	for i := range payloads {
		items[i].Body = payloads[i]
	}
	raw, err := json.Marshal(struct {
		Messages []item `json:"messages"`
	}{Messages: items})
	if err != nil {
		return err
	}
	var res struct {
		Messages []struct {
			ID string `json:"id"`
		} `json:"messages"`
	}
	if err := c.postJSON(ctx, "batch", raw, &res); err != nil {
		return err
	}
	if len(res.Messages) != len(payloads) {
		return fmt.Errorf("batch returned %d receipts, want %d", len(res.Messages), len(payloads))
	}
	return nil
}

func (c *plainQueueClient) receive(ctx context.Context, limit, waitMs int) ([]plainDelivery, error) {
	var buf bytes.Buffer
	buf.WriteString(`{"limit":`)
	buf.WriteString(strconv.Itoa(limit))
	if waitMs > 0 {
		buf.WriteString(`,"waitMs":`)
		buf.WriteString(strconv.Itoa(waitMs))
	}
	buf.WriteByte('}')
	var res plainReceiveResp
	if err := c.postJSON(ctx, "receive", buf.Bytes(), &res); err != nil {
		return nil, err
	}
	return res.Messages, nil
}

func (c *plainQueueClient) ack(ctx context.Context, id, lease string) error {
	raw, err := json.Marshal(plainAckItem{ID: id, Lease: lease})
	if err != nil {
		return err
	}
	return c.postJSON(ctx, "ack", raw, nil)
}

func (c *plainQueueClient) ackBatch(ctx context.Context, items []plainAckItem) (plainAckBatchResp, error) {
	var res plainAckBatchResp
	raw, err := json.Marshal(struct {
		Messages []plainAckItem `json:"messages"`
	}{Messages: items})
	if err != nil {
		return res, err
	}
	err = c.postJSON(ctx, "ack/batch", raw, &res)
	return res, err
}

func parseQueueEnv() *queueBenchEnv {
	secs := 3.0
	if s := os.Getenv("TS_QUEUE_SECS"); s != "" {
		v, err := strconv.ParseFloat(s, 64)
		if err != nil || v <= 0 {
			fatal(fmt.Errorf("invalid TS_QUEUE_SECS: %s", s))
		}
		secs = v
	}
	run := 1
	if s := os.Getenv("TS_QUEUE_RUN"); s != "" {
		v, err := strconv.Atoi(s)
		if err != nil {
			fatal(fmt.Errorf("invalid TS_QUEUE_RUN: %s", s))
		}
		run = v
	}
	variant := os.Getenv("TS_QUEUE_VARIANT")
	if variant == "" {
		variant = "sdk"
	}
	label := os.Getenv("TS_QUEUE_LABEL")
	if label == "" {
		label = variant
	}
	payloads := []int{256, 4096}
	if s := os.Getenv("TS_QUEUE_PAYLOADS"); s != "" {
		payloads = nil
		for _, part := range strings.Split(s, ",") {
			v, err := strconv.Atoi(strings.TrimSpace(part))
			if err != nil || v <= 0 {
				fatal(fmt.Errorf("invalid payload size: %s", part))
			}
			payloads = append(payloads, v)
		}
	}
	scenarios := []string{
		"send_1", "send_64", "send_batch_100",
		"recv_ack_1", "recv_ack_64",
		"consume_1", "consume_16", "consume_64",
		"wakeup",
	}
	if s := os.Getenv("TS_QUEUE_SCENARIOS"); s != "" {
		scenarios = nil
		for _, part := range strings.Split(s, ",") {
			trimmed := strings.TrimSpace(part)
			if trimmed != "" {
				scenarios = append(scenarios, trimmed)
			}
		}
	}
	return &queueBenchEnv{
		url:       required("TS_URL"),
		apiKey:    required("TS_KEY"),
		projectID: os.Getenv("TS_PROJECT"),
		database:  required("TS_DB"),
		variant:   variant,
		run:       run,
		secs:      secs,
		payloads:  payloads,
		scenarios: scenarios,
		label:     label,
	}
}

func emitQueue(r queueBenchResult) {
	encoded, err := json.Marshal(r)
	if err != nil {
		fatal(err)
	}
	fmt.Fprintf(os.Stdout, "@@QUEUE %s\n", encoded)
}

func runQueueBenchMain() {
	env := parseQueueEnv()
	failed := false
	client, err := ts.NewClient(ts.ClientOptions{URL: env.url, APIKey: env.apiKey})
	if err != nil {
		fatal(err)
	}
	db := client.DB(env.database)
	if env.projectID != "" {
		db = client.DBForProject(env.projectID, env.database)
	}
	if p := os.Getenv("TS_QUEUE_CPUPROF"); p != "" {
		f, err := os.Create(p)
		if err != nil {
			fatal(err)
		}
		if err := pprof.StartCPUProfile(f); err != nil {
			fatal(err)
		}
		defer func() {
			pprof.StopCPUProfile()
			_ = f.Close()
		}()
	}
	for _, size := range env.payloads {
		for _, scenario := range env.scenarios {
			res := runQueueScenario(env, db, scenario, size)
			emitQueue(res)
			if res.Error != "" {
				logf("[%s r%d] %s %dB ERROR: %s", res.Variant, res.Run, res.Scenario, size, res.Error)
				failed = true
			} else {
				logf("[%s r%d] %-15s %4dB  %8.1f msg/s  cpu %6.1f us/msg  alloc %6.1f (%7.0f B/msg)  msgs=%d verified=%v",
					res.Variant, res.Run, res.Scenario, size, res.MsgsPerSec, res.CpuUsPerMsg, res.AllocsPerMsg, res.AllocBytesPerMsg, res.Messages, res.Verified)
			}
		}
	}
	if p := os.Getenv("TS_QUEUE_MEMPROF"); p != "" {
		f, err := os.Create(p)
		if err != nil {
			fatal(err)
		}
		runtime.GC()
		if err := pprof.WriteHeapProfile(f); err != nil {
			fatal(err)
		}
		_ = f.Close()
	}
	if failed {
		os.Exit(1)
	}
}
