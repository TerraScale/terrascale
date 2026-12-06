package terrascale

import (
	"context"
	"encoding/json"
	"errors"
	"io"
	"net/http"
	"time"
)

type liveOutcomeKind int

const (
	liveOutcomeEnded liveOutcomeKind = iota
	liveOutcomeResync
	liveOutcomeTerminal
	liveOutcomeAborted
)

type liveOutcome struct {
	kind      liveOutcomeKind
	err       *SdkError
	status    LiveStatus
	delivered bool
	retry     time.Duration
	shutdown  bool
}

type liveSent struct {
	body    json.RawMessage
	resumed map[string]struct{}
}

func (s *LiveSession) requestLocked() (*liveSent, *SdkError) {
	queries := make(map[string]LiveQueryInput, len(s.entries))
	var resume map[string]LiveResumeEntry
	var resumed map[string]struct{}
	for name, e := range s.entries {
		if e.invalid != nil {
			continue
		}
		queries[name] = e.input
		if !e.resume {
			continue
		}
		if state, ok := e.store.ResumeEntry(); ok {
			if resume == nil {
				resume = make(map[string]LiveResumeEntry)
				resumed = make(map[string]struct{})
			}
			resume[name] = state
			resumed[name] = struct{}{}
		}
	}
	if len(queries) == 0 {
		return nil, nil
	}
	body, err := marshalJSON(LiveRequest{Queries: queries, Resume: resume})
	if err != nil {
		return nil, invalidRequestError("Failed to encode request body: "+err.Error(), err)
	}
	return &liveSent{body: body, resumed: resumed}, nil
}

func (s *LiveSession) loop(ctx context.Context, cancel context.CancelFunc) {
	defer s.exit()
	defer cancel()
	path, perr := s.path("live")
	if perr != nil {
		s.broadcast(ctx, LiveStatusError, rtSdkError(perr))
		return
	}
	base := s.cfg.baseDelay
	attempts, resyncs := 0, 0
	for {
		s.mu.Lock()
		if ctx.Err() != nil || s.closed {
			s.mu.Unlock()
			return
		}
		sent, encErr := s.requestLocked()
		s.mu.Unlock()
		if encErr != nil {
			s.broadcast(ctx, LiveStatusError, encErr)
			return
		}
		if sent == nil {
			return
		}
		attemptCtx, attemptCancel := context.WithCancel(ctx)
		resp, err := s.t.stream(attemptCtx, &call{method: http.MethodPost, path: path, json: sent.body, accept: liveAcceptEventStream, headers: s.cfg.headers})
		if ctx.Err() != nil {
			if err == nil {
				resp.Body.Close()
			}
			attemptCancel()
			return
		}
		if err != nil {
			attemptCancel()
			sdkErr := rtSdkError(err)
			if !sdkErr.Retryable() || s.cfg.attemptsExhausted(attempts) {
				s.broadcast(ctx, LiveStatusError, sdkErr)
				return
			}
			s.broadcast(ctx, LiveStatusReconnecting, sdkErr)
			liveSleep(ctx, s.cfg.backoff(sdkErr, attempts, base))
			attempts++
			continue
		}
		s.mu.Lock()
		if ctx.Err() == nil {
			s.openedLocked(sent.resumed)
		}
		s.unlockAndFlush()
		out := s.consume(ctx, attemptCtx, attemptCancel, resp)
		resp.Body.Close()
		attemptCancel()
		if ctx.Err() != nil || out.kind == liveOutcomeAborted {
			return
		}
		if out.kind == liveOutcomeTerminal {
			s.broadcast(ctx, out.status, out.err)
			return
		}
		if out.delivered {
			attempts = 0
		}
		if out.kind == liveOutcomeResync {
			resyncs++
			if resyncs > 2 {
				liveSleep(ctx, s.cfg.backoff(nil, min(resyncs-3, 16), base))
			}
			continue
		}
		resyncs = 0
		if s.cfg.attemptsExhausted(attempts) {
			s.broadcast(ctx, LiveStatusError, out.err)
			return
		}
		s.broadcast(ctx, LiveStatusReconnecting, out.err)
		wait := out.retry
		if !out.shutdown {
			wait = s.cfg.backoff(nil, attempts, base)
			attempts++
		}
		liveSleep(ctx, wait)
	}
}

func (s *LiveSession) consume(ctx, attemptCtx context.Context, attemptCancel context.CancelFunc, resp *http.Response) liveOutcome {
	if rtNullBody(resp) {
		err := NewSdkError(KindParse, CodeInvalidEventStream, "The live stream response had no body.", resp.StatusCode, nil)
		return liveOutcome{kind: liveOutcomeEnded, err: err}
	}
	parser := SSEParser{lazy: true}
	guard := newSSEIdleGuard(s.cfg.idle, attemptCancel)
	defer guard.disarm()
	delivered := false
	var retry time.Duration
	hasRetry := false
	var outcome *liveOutcome
	pumpErr := pumpSSE(attemptCtx, resp.Body, &parser, guard, func(ev SSEEvent) bool {
		if ev.HasRetry {
			retry, hasRetry = ev.Retry, true
		}
		s.mu.Lock()
		if ctx.Err() != nil {
			s.mu.Unlock()
			return false
		}
		out, reconnect := s.eventLocked(ev.Event, parser.eventData(&ev), delivered, retry, hasRetry)
		if reconnect {
			s.connectLocked()
		}
		s.unlockAndFlush()
		if ev.Event == "live" {
			delivered = true
		}
		if out != nil {
			outcome = out
			return false
		}
		return !reconnect
	})
	if outcome != nil {
		return *outcome
	}
	if ctx.Err() != nil {
		return liveOutcome{kind: liveOutcomeAborted}
	}
	if errors.Is(pumpErr, errSSEOverflow) {
		return liveOutcome{kind: liveOutcomeTerminal, status: LiveStatusError, err: sseOverflowError()}
	}
	var err *SdkError
	switch {
	case errors.Is(pumpErr, errSSEIdle):
		err = liveIdleError(s.cfg.idle)
	case pumpErr == nil || pumpErr == io.EOF:
		err = NewSdkError(KindNetwork, CodeStreamEnded, "The live stream ended.", 0, nil)
	default:
		err = rtSdkError(pumpErr)
	}
	return liveOutcome{kind: liveOutcomeEnded, err: err, delivered: delivered, retry: retry}
}

func (s *LiveSession) eventLocked(event string, data []byte, delivered bool, retry time.Duration, hasRetry bool) (*liveOutcome, bool) {
	switch event {
	case "live":
		w, queries, ok := parseLiveFrame(data, s.storeFor)
		var resync []*liveEntry
		reconnect := false
		if !ok {
			resync = make([]*liveEntry, 0, len(s.entries))
			for _, e := range s.entries {
				resync = append(resync, e)
			}
		} else {
			resync, reconnect = s.applyLocked(w, queries)
		}
		if len(resync) == 0 {
			return nil, reconnect
		}
		for _, e := range resync {
			e.resume = false
			e.store.Invalidate()
		}
		return &liveOutcome{kind: liveOutcomeResync, delivered: true}, reconnect
	case "error":
		wire := ParseWireError(data)
		if wire.Q != "" {
			if e := s.entries[wire.Q]; e != nil {
				e.store.SetStatus(LiveStatusError, liveWireError(wire, string(data)))
				e.store.Refresh()
			}
			return nil, false
		}
		err := liveWireError(wire, string(data))
		if wire.Retryable {
			return &liveOutcome{kind: liveOutcomeEnded, err: err, delivered: delivered, retry: retry}, false
		}
		return &liveOutcome{kind: liveOutcomeTerminal, status: LiveStatusError, err: err}, false
	case "revoked":
		reason := ParseWireReason(data, "revoked").Reason
		err := NewSdkError(KindHTTP, reason, "The live stream was revoked ("+reason+").", 401, nil)
		return &liveOutcome{kind: liveOutcomeTerminal, status: LiveStatusError, err: err}, false
	case "closed":
		reason := ParseWireReason(data, "closed").Reason
		err := NewSdkError(KindHTTP, reason, "The live stream was closed ("+reason+").", 404, nil)
		return &liveOutcome{kind: liveOutcomeTerminal, status: LiveStatusClosed, err: err}, false
	case "shutdown":
		reason := ParseWireReason(data, "shutdown").Reason
		err := NewSdkError(KindNetwork, CodeServerShuttingDown, "The server is shutting down ("+reason+").", 0, nil)
		wait := liveShutdownRetry
		if hasRetry {
			wait = retry
		}
		return &liveOutcome{kind: liveOutcomeEnded, err: err, delivered: delivered, retry: wait, shutdown: true}, false
	}
	return nil, false
}

func (s *LiveSession) applyLocked(w *LiveWatermark, queries []liveFrameQuery) ([]*liveEntry, bool) {
	s.watermark = w
	s.status = LiveStatusLive
	s.err = nil
	var resync []*liveEntry
	reconnect := false
	for _, q := range queries {
		e := s.entries[q.name]
		if e == nil || e.invalid != nil {
			continue
		}
		outcome, digest, reset := liveApplyWire(e.store, q.raw, q.wire, w)
		if outcome == LiveDeltaResync {
			resync = append(resync, e)
			continue
		}
		e.resume = true
		e.store.SetStatus(LiveStatusLive, nil)
		e.touched = true
		if s.checkLocked(e, digest, reset) {
			reconnect = true
		}
	}
	settled := s.layer.observeLocked(w)
	for _, e := range s.entries {
		if e.touched || liveContains(settled, e.store.Collection()) {
			e.touched = false
			e.store.Refresh()
		}
	}
	return resync, reconnect
}

func (s *LiveSession) checkLocked(e *liveEntry, digest string, reset bool) bool {
	if !s.verify || e.store.Kind() == LiveKindAggregate || digest == "" {
		return false
	}
	if e.store.VerifyDigest(digest) {
		return false
	}
	if reset {
		s.verify = false
		return false
	}
	e.resume = false
	e.store.Invalidate()
	return true
}

func (s *LiveSession) storeFor(name string) *LiveStore {
	if e := s.entries[name]; e != nil && e.invalid == nil {
		return e.store
	}
	return nil
}

func liveApplyWire(store *LiveStore, raw json.RawMessage, w *deltaWire, at *LiveWatermark) (LiveDeltaOutcome, string, bool) {
	if store.Closed() {
		return LiveDeltaApplied, "", false
	}
	if w == nil {
		var ok bool
		if w, ok = decodeDeltaWire(raw); !ok {
			return store.resync(), "", false
		}
	}
	return store.apply(w, at), string(w.D), bool(w.Reset)
}

func liveContains(list []string, s string) bool {
	for _, v := range list {
		if v == s {
			return true
		}
	}
	return false
}
