package main

import (
	"bytes"
	"context"
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"net/url"
	"strings"
	"sync"

	"time"

	"github.com/gorilla/websocket"
)

type tsClient struct {
	baseURL string
	apiKey  string
	http    *http.Client
}

type tsSendResponse struct {
	ID        string `json:"id"`
	Duplicate bool   `json:"duplicate"`
}

type tsBatchResponse struct {
	Messages []tsSendResponse `json:"messages"`
}

type tsReceiveRequest struct {
	Limit  int `json:"limit"`
	WaitMs int `json:"waitMs"`
}

type tsQueueDelivery struct {
	ID      string          `json:"id"`
	Body    json.RawMessage `json:"body"`
	Group   string          `json:"group,omitempty"`
	Attempt int             `json:"attempt"`
	Lease   string          `json:"lease"`
}

type tsReceiveResponse struct {
	Messages []tsQueueDelivery `json:"messages"`
}

type tsAckRequest struct {
	ID    string `json:"id"`
	Lease string `json:"lease"`
}

type tsAckResponse struct {
	ID string `json:"id"`
}

type tsQueueStats struct {
	Name              string `json:"name"`
	Ready             int64  `json:"ready"`
	Delayed           int64  `json:"delayed"`
	InFlight          int64  `json:"inFlight"`
	Dead              int64  `json:"dead"`
	MaxAttempts       int    `json:"maxAttempts"`
	VisibilitySeconds int    `json:"visibilitySeconds"`
	Enqueued          int64  `json:"enqueued"`
	Acknowledged      int64  `json:"acknowledged"`
}

type tsQueuesListResponse struct {
	Queues []tsQueueStats `json:"queues"`
}

type tsChannelFrame struct {
	Op      string          `json:"op"`
	Channel string          `json:"channel,omitempty"`
	Event   string          `json:"event,omitempty"`
	Data    json.RawMessage `json:"data,omitempty"`
	Code    string          `json:"code,omitempty"`
	Message string          `json:"message,omitempty"`
}

func newTSClient(cfg BenchConfig) *tsClient {
	poolSize := cfg.Concurrency * 2
	if cfg.BatchConcurrency*2 > poolSize {
		poolSize = cfg.BatchConcurrency * 2
	}
	if poolSize < 64 {
		poolSize = 64
	}
	transport := &http.Transport{
		MaxIdleConns:        poolSize,
		MaxIdleConnsPerHost: poolSize,
		IdleConnTimeout:     90 * time.Second,
		DisableCompression:  !cfg.HTTPCompression,
	}
	return &tsClient{
		baseURL: strings.TrimRight(cfg.TSBaseURL, "/"),
		apiKey:  cfg.TSAPIKey,
		http: &http.Client{
			Transport: transport,
			Timeout:   cfg.RequestTimeout,
		},
	}
}

func (c *tsClient) Close() {
	c.http.CloseIdleConnections()
}

func (c *tsClient) doJSON(ctx context.Context, method, path string, reqBody []byte, out any) error {
	var bodyReader io.Reader
	if reqBody != nil {
		bodyReader = bytes.NewReader(reqBody)
	}
	req, err := http.NewRequestWithContext(ctx, method, c.baseURL+path, bodyReader)
	if err != nil {
		return err
	}
	if c.apiKey != "" {
		req.Header.Set("Authorization", "Bearer "+c.apiKey)
	}
	if reqBody != nil {
		req.Header.Set("Content-Type", "application/json")
	}
	req.Header.Set("Accept", "application/json")

	resp, err := c.http.Do(req)
	if err != nil {
		return err
	}
	defer func() {
		_, _ = io.Copy(io.Discard, resp.Body)
		_ = resp.Body.Close()
	}()
	raw, err := io.ReadAll(resp.Body)
	if err != nil {
		return err
	}
	if resp.StatusCode < 200 || resp.StatusCode >= 300 {
		snippet := string(raw)
		if len(snippet) > 240 {
			snippet = snippet[:240]
		}
		return fmt.Errorf("%s %s -> HTTP %d: %s", method, path, resp.StatusCode, strings.TrimSpace(snippet))
	}
	if out != nil {
		if err := json.Unmarshal(raw, out); err != nil {
			return fmt.Errorf("decode %s %s: %w", method, path, err)
		}
	}
	return nil
}

func appendMessage(dst, payload []byte) []byte {
	dst = append(dst, `{"body":`...)
	dst = append(dst, payload...)
	return append(dst, '}')
}

func (c *tsClient) sendOne(ctx context.Context, queue string, payload []byte) (tsSendResponse, error) {
	reqBytes := appendMessage(make([]byte, 0, len(payload)+9), payload)
	var resp tsSendResponse
	err := c.doJSON(ctx, http.MethodPost, "/queues/"+url.PathEscape(queue)+"/send", reqBytes, &resp)
	return resp, err
}

func (c *tsClient) sendBatch(ctx context.Context, queue string, payloads [][]byte) (tsBatchResponse, error) {
	size := 15
	for _, p := range payloads {
		size += len(p) + 10
	}
	reqBytes := append(make([]byte, 0, size), `{"messages":[`...)
	for i, p := range payloads {
		if i != 0 {
			reqBytes = append(reqBytes, ',')
		}
		reqBytes = appendMessage(reqBytes, p)
	}
	reqBytes = append(reqBytes, ']', '}')
	var resp tsBatchResponse
	err := c.doJSON(ctx, http.MethodPost, "/queues/"+url.PathEscape(queue)+"/batch", reqBytes, &resp)
	return resp, err
}

func (c *tsClient) receive(ctx context.Context, queue string, limit int) (tsReceiveResponse, error) {
	waitMs := int(min(30000, c.http.Timeout.Milliseconds()))
	reqBytes, err := json.Marshal(tsReceiveRequest{Limit: limit, WaitMs: waitMs})
	if err != nil {
		return tsReceiveResponse{}, err
	}
	var resp tsReceiveResponse
	err = c.doJSON(ctx, http.MethodPost, "/queues/"+url.PathEscape(queue)+"/receive", reqBytes, &resp)
	return resp, err
}

func (c *tsClient) ack(ctx context.Context, queue, id, lease string) error {
	reqBytes, err := json.Marshal(tsAckRequest{ID: id, Lease: lease})
	if err != nil {
		return err
	}
	var resp tsAckResponse
	return c.doJSON(ctx, http.MethodPost, "/queues/"+url.PathEscape(queue)+"/ack", reqBytes, &resp)
}

func (c *tsClient) getQueueStats(ctx context.Context, queue string) (*tsQueueStats, error) {
	var list tsQueuesListResponse
	if err := c.doJSON(ctx, http.MethodGet, "/queues", nil, &list); err != nil {
		return nil, err
	}
	for i := range list.Queues {
		if list.Queues[i].Name == queue {
			return &list.Queues[i], nil
		}
	}
	return nil, fmt.Errorf("queue %q not found in GET /queues", queue)
}

func (c *tsClient) wsURL() (string, error) {
	u, err := url.Parse(c.baseURL + "/channels/socket")
	if err != nil {
		return "", err
	}
	switch u.Scheme {
	case "http":
		u.Scheme = "ws"
	case "https":
		u.Scheme = "wss"
	default:
		return "", fmt.Errorf("unsupported base url scheme %q", u.Scheme)
	}
	return u.String(), nil
}

func (c *tsClient) dialChannelWS(ctx context.Context, channel string) (*websocket.Conn, error) {
	wsEndpoint, err := c.wsURL()
	if err != nil {
		return nil, err
	}
	headers := http.Header{}
	if c.apiKey != "" {
		headers.Set("Authorization", "Bearer "+c.apiKey)
	}
	dialer := websocket.Dialer{
		HandshakeTimeout: c.http.Timeout,
		ReadBufferSize:   65536,
		WriteBufferSize:  65536,
	}
	conn, resp, err := dialer.DialContext(ctx, wsEndpoint, headers)
	if err != nil {
		if resp != nil {
			body, _ := io.ReadAll(resp.Body)
			_ = resp.Body.Close()
			return nil, fmt.Errorf("ws dial HTTP %d: %s (%w)", resp.StatusCode, strings.TrimSpace(string(body)), err)
		}
		return nil, err
	}
	subFrame, _ := json.Marshal(tsChannelFrame{Op: "subscribe", Channel: channel})
	if err := conn.WriteMessage(websocket.TextMessage, subFrame); err != nil {
		_ = conn.Close()
		return nil, fmt.Errorf("ws subscribe write: %w", err)
	}
	_ = conn.SetReadDeadline(time.Now().Add(c.http.Timeout))
	_, raw, err := conn.ReadMessage()
	_ = conn.SetReadDeadline(time.Time{})
	if err != nil {
		_ = conn.Close()
		return nil, fmt.Errorf("ws subscribe ack read: %w", err)
	}
	var ack tsChannelFrame
	if err := json.Unmarshal(raw, &ack); err != nil {
		_ = conn.Close()
		return nil, fmt.Errorf("ws subscribe ack decode: %w", err)
	}
	if ack.Op != "subscribed" || ack.Channel != channel {
		_ = conn.Close()
		return nil, fmt.Errorf("ws subscribe failed: op=%q code=%q msg=%q", ack.Op, ack.Code, ack.Message)
	}
	return conn, nil
}

func RunTerraScaleSuite(cfg BenchConfig, pf *PayloadFactory) []ScenarioResult {
	client := newTSClient(cfg)
	defer client.Close()

	var results []ScenarioResult
	ordered := []struct {
		name string
		fn   func(*tsClient, BenchConfig, *PayloadFactory) ScenarioResult
	}{
		{"durable-single-seq", runTSDurableSingleSeq},
		{"durable-single-conc", runTSDurableSingleConc},
		{"durable-batch-seq", runTSDurableBatchSeq},
		{"durable-batch-conc", runTSDurableBatchConc},
		{"durable-e2e-roundtrip", runTSDurableE2E},
		{"pubsub-latency", runTSPubSubLatency},
		{"pubsub-throughput", runTSPubSubThroughput},
	}
	var dispatch dispatchCheck
	for _, sc := range ordered {
		if !cfg.Scenarios[sc.name] {
			continue
		}
		result := sc.fn(client, cfg, pf)
		if cfg.VerifyDispatch && result.Verified && strings.HasPrefix(sc.name, "durable-") {
			dispatch.verify(cfg, &result)
		}
		results = append(results, result)
	}
	return results
}

func verifyTSQueueAndSample(ctx context.Context, client *tsClient, pf *PayloadFactory, queue string, result ScenarioResult) (bool, string) {
	expectedTotal := int64(result.WarmupMsgs + result.Messages)
	stats, err := client.getQueueStats(ctx, queue)
	if err != nil {
		return false, fmt.Sprintf("stats check failed: %v", err)
	}
	if stats.Enqueued != expectedTotal || stats.Ready != expectedTotal {
		return false, fmt.Sprintf("count mismatch: enqueued=%d ready=%d expected=%d", stats.Enqueued, stats.Ready, expectedTotal)
	}
	sampleCount := result.WarmupMsgs + min(100, result.Messages)
	seen := make(map[uint64]bool, sampleCount)
	var last tsQueueDelivery
	for len(seen) < sampleCount {
		rec, err := client.receive(ctx, queue, min(100, sampleCount-len(seen)))
		if err != nil {
			return false, fmt.Sprintf("sample receive failed: %v", err)
		}
		if len(rec.Messages) == 0 {
			return false, fmt.Sprintf("sample ended after %d messages", len(seen))
		}
		for _, msg := range rec.Messages {
			var payload BenchPayload
			if err := json.Unmarshal(msg.Body, &payload); err != nil {
				return false, fmt.Sprintf("invalid sample: %v", err)
			}
			seq := payload.Seq
			if seq == 0 || seq > uint64(expectedTotal) || seen[seq] || msg.Attempt != 1 ||
				(seq <= uint64(result.WarmupMsgs)) != (len(seen) < result.WarmupMsgs) ||
				result.Concurrency == 1 && seq != uint64(len(seen)+1) {
				return false, fmt.Sprintf("unexpected sample sequence %d at position %d", seq, len(seen)+1)
			}
			if !bytes.Equal(msg.Body, pf.BuildBytes(seq)) {
				return false, fmt.Sprintf("invalid payload at sequence %d", seq)
			}
			seen[seq] = true
			last = msg
		}
	}
	if err := client.ack(ctx, queue, last.ID, last.Lease); err != nil {
		return false, fmt.Sprintf("sample ack failed: %v", err)
	}
	return true, fmt.Sprintf("readyBeforeSample=%d verifiedWarmup=%d verifiedMeasured=%d acked=1", stats.Ready, result.WarmupMsgs, len(seen)-result.WarmupMsgs)
}

func runTSDurableSingleSeq(client *tsClient, cfg BenchConfig, pf *PayloadFactory) ScenarioResult {
	res := ScenarioResult{
		Target:       "terrascale",
		Scenario:     "durable-single-seq",
		Durability:   "wal(sync=normal)",
		Concurrency:  1,
		BatchSize:    1,
		WarmupMsgs:   cfg.WarmupSingle,
		Messages:     cfg.CountSingle,
		Operations:   cfg.CountSingle,
		PayloadBytes: pf.SampleBytes(),
	}
	ctx := context.Background()
	queue := fmt.Sprintf("bench_%s_ss", cfg.RunID)

	for i := 0; i < cfg.WarmupSingle; i++ {
		resp, err := client.sendOne(ctx, queue, pf.BuildBytes(uint64(i+1)))
		if err != nil {
			res.Error = fmt.Sprintf("warmup failed at %d: %v", i, err)
			return res
		}
		if resp.ID == "" || resp.Duplicate {
			res.Error = fmt.Sprintf("warmup invalid response at %d: id=%q dup=%v", i, resp.ID, resp.Duplicate)
			return res
		}
	}

	samples := make([]int64, cfg.CountSingle)
	start := time.Now()
	for i := 0; i < cfg.CountSingle; i++ {
		payload := pf.BuildBytes(uint64(cfg.WarmupSingle + i + 1))
		t0 := time.Now()
		resp, err := client.sendOne(ctx, queue, payload)
		samples[i] = time.Since(t0).Nanoseconds()
		if err != nil {
			res.Error = fmt.Sprintf("send failed at %d: %v", i, err)
			return res
		}
		if resp.ID == "" || resp.Duplicate {
			res.Error = fmt.Sprintf("invalid send response at %d: id=%q dup=%v", i, resp.ID, resp.Duplicate)
			return res
		}
	}
	elapsed := time.Since(start)

	ok, detail := verifyTSQueueAndSample(ctx, client, pf, queue, res)
	res.Verified = ok
	res.VerifyDetail = detail
	return FinalizeResult(res, samples, elapsed)
}

func runTSDurableSingleConc(client *tsClient, cfg BenchConfig, pf *PayloadFactory) ScenarioResult {
	workers := cfg.Concurrency
	if workers < 1 {
		workers = 1
	}
	totalMsgs := cfg.CountConc
	totalWarm := cfg.WarmupConc

	res := ScenarioResult{
		Target:       "terrascale",
		Scenario:     "durable-single-conc",
		Durability:   "wal(sync=normal)",
		Concurrency:  workers,
		BatchSize:    1,
		WarmupMsgs:   totalWarm,
		Messages:     totalMsgs,
		Operations:   totalMsgs,
		PayloadBytes: pf.SampleBytes(),
	}
	ctx := context.Background()
	queue := fmt.Sprintf("bench_%s_sc", cfg.RunID)

	var warmErr firstFailure
	var warmWG sync.WaitGroup
	for w := 0; w < workers; w++ {
		warmWG.Add(1)
		go func(idx int) {
			defer warmWG.Done()
			for i := idx; i < cfg.WarmupConc; i += workers {
				resp, err := client.sendOne(ctx, queue, pf.BuildBytes(uint64(i+1)))
				if err != nil {
					warmErr.Store(err)
					return
				}
				if resp.ID == "" || resp.Duplicate {
					warmErr.Store(fmt.Errorf("invalid warmup response: id=%q dup=%v", resp.ID, resp.Duplicate))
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
				seq := uint64(totalWarm + i + 1)
				payload := pf.BuildBytes(seq)
				t0 := time.Now()
				resp, err := client.sendOne(ctx, queue, payload)
				samples[i] = time.Since(t0).Nanoseconds()
				if err != nil {
					firstErr.Store(err)
					return
				}
				if resp.ID == "" || resp.Duplicate {
					firstErr.Store(fmt.Errorf("invalid send response: id=%q dup=%v", resp.ID, resp.Duplicate))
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

	ok, detail := verifyTSQueueAndSample(ctx, client, pf, queue, res)
	res.Verified = ok
	res.VerifyDetail = detail
	return FinalizeResult(res, samples, elapsed)
}

func buildBatchPayloads(pf *PayloadFactory, startSeq uint64, batchSize int) [][]byte {
	out := make([][]byte, batchSize)
	for i := 0; i < batchSize; i++ {
		out[i] = pf.BuildBytes(startSeq + uint64(i))
	}
	return out
}

func validateBatchResponse(resp tsBatchResponse, expected int) error {
	if len(resp.Messages) != expected {
		return fmt.Errorf("batch response count %d != %d", len(resp.Messages), expected)
	}
	for i, m := range resp.Messages {
		if m.ID == "" || m.Duplicate {
			return fmt.Errorf("batch item %d invalid: id=%q dup=%v", i, m.ID, m.Duplicate)
		}
	}
	return nil
}

func runTSDurableBatchSeq(client *tsClient, cfg BenchConfig, pf *PayloadFactory) ScenarioResult {
	totalWarm := cfg.WarmupBatches * cfg.BatchSize
	totalMsgs := cfg.CountBatches * cfg.BatchSize
	res := ScenarioResult{
		Target:       "terrascale",
		Scenario:     "durable-batch-seq",
		Durability:   "wal(sync=normal)",
		Concurrency:  1,
		BatchSize:    cfg.BatchSize,
		WarmupMsgs:   totalWarm,
		Messages:     totalMsgs,
		Operations:   cfg.CountBatches,
		PayloadBytes: pf.SampleBytes(),
	}
	ctx := context.Background()
	queue := fmt.Sprintf("bench_%s_bs", cfg.RunID)

	for b := 0; b < cfg.WarmupBatches; b++ {
		resp, err := client.sendBatch(ctx, queue, buildBatchPayloads(pf, uint64(b*cfg.BatchSize+1), cfg.BatchSize))
		if err != nil {
			res.Error = fmt.Sprintf("warmup batch %d failed: %v", b, err)
			return res
		}
		if err := validateBatchResponse(resp, cfg.BatchSize); err != nil {
			res.Error = fmt.Sprintf("warmup batch %d invalid: %v", b, err)
			return res
		}
	}

	samples := make([]int64, cfg.CountBatches)
	start := time.Now()
	for b := 0; b < cfg.CountBatches; b++ {
		t0 := time.Now()
		payloads := buildBatchPayloads(pf, uint64(totalWarm+b*cfg.BatchSize+1), cfg.BatchSize)
		resp, err := client.sendBatch(ctx, queue, payloads)
		samples[b] = time.Since(t0).Nanoseconds()
		if err != nil {
			res.Error = fmt.Sprintf("batch %d failed: %v", b, err)
			return res
		}
		if err := validateBatchResponse(resp, cfg.BatchSize); err != nil {
			res.Error = fmt.Sprintf("batch %d invalid: %v", b, err)
			return res
		}
	}
	elapsed := time.Since(start)

	ok, detail := verifyTSQueueAndSample(ctx, client, pf, queue, res)
	res.Verified = ok
	res.VerifyDetail = detail
	return FinalizeResult(res, samples, elapsed)
}

func runTSDurableBatchConc(client *tsClient, cfg BenchConfig, pf *PayloadFactory) ScenarioResult {
	workers := cfg.BatchConcurrency
	if workers < 1 {
		workers = 1
	}
	totalBatches := cfg.CountBatchesConc
	totalMsgs := totalBatches * cfg.BatchSize

	totalWarm := cfg.WarmupBatchesConc * cfg.BatchSize

	res := ScenarioResult{
		Target:       "terrascale",
		Scenario:     "durable-batch-conc",
		Durability:   "wal(sync=normal)",
		Concurrency:  workers,
		BatchSize:    cfg.BatchSize,
		WarmupMsgs:   totalWarm,
		Messages:     totalMsgs,
		Operations:   totalBatches,
		PayloadBytes: pf.SampleBytes(),
	}
	ctx := context.Background()
	queue := fmt.Sprintf("bench_%s_bc", cfg.RunID)

	var warmErr firstFailure
	var warmWG sync.WaitGroup
	for w := 0; w < workers; w++ {
		warmWG.Add(1)
		go func(idx int) {
			defer warmWG.Done()
			for b := idx; b < cfg.WarmupBatchesConc; b += workers {
				seq := uint64(b*cfg.BatchSize + 1)
				resp, err := client.sendBatch(ctx, queue, buildBatchPayloads(pf, seq, cfg.BatchSize))
				if err != nil {
					warmErr.Store(err)
					return
				}
				if err := validateBatchResponse(resp, cfg.BatchSize); err != nil {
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
				seq := uint64(totalWarm + b*cfg.BatchSize + 1)
				t0 := time.Now()
				payloads := buildBatchPayloads(pf, seq, cfg.BatchSize)
				resp, err := client.sendBatch(ctx, queue, payloads)
				samples[b] = time.Since(t0).Nanoseconds()
				if err != nil {
					firstErr.Store(err)
					return
				}
				if err := validateBatchResponse(resp, cfg.BatchSize); err != nil {
					firstErr.Store(err)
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

	ok, detail := verifyTSQueueAndSample(ctx, client, pf, queue, res)
	res.Verified = ok
	res.VerifyDetail = detail
	return FinalizeResult(res, samples, elapsed)
}
