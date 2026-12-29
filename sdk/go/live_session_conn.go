package terrascale

import (
	"context"
	"encoding/json"
	"errors"
	"io"
	"net/http"
	"sync/atomic"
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
	kind     liveOutcomeKind
	err      *SdkError
	status   LiveStatus
	verified bool
	applied  bool
	tooLarge bool
	retry    time.Duration
	shutdown bool
}

type liveRequestBody struct {
	Queries       map[string]json.RawMessage `json:"queries"`
	Resume        map[string]LiveResumeEntry `json:"resume,omitempty"`
	MaxEventBytes int                        `json:"maxEventBytes"`
}

type liveSent struct {
	body    json.RawMessage
	resumed map[string]struct{}
}

func (s *LiveSession) requestLocked() (*liveSent, *SdkError) {
	queries := make(map[string]json.RawMessage, len(s.entries))
	var resume map[string]LiveResumeEntry
	var resumed map[string]struct{}
	for name, e := range s.entries {
		if e.invalid != nil || e.excluded {
			continue
		}
		queries[name] = e.query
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
	body, err := marshalJSON(liveRequestBody{Queries: queries, Resume: resume, MaxEventBytes: s.cfg.maxEvent})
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
	reauthed := false
	var tooLarge *SdkError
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
		if s.t == nil {
			s.broadcast(ctx, LiveStatusError, validationError("Live session has no transport."))
			return
		}
		attemptCtx, attemptCancel := context.WithCancel(ctx)
		resp, err := s.t.stream(withSingleAttempt(attemptCtx), &call{method: http.MethodPost, path: path, json: sent.body, accept: liveAcceptEventStream, headers: s.cfg.headers, idem: true, contain: true, maxAttempts: 1})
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
			if !streamReconnectable(sdkErr) || s.cfg.attemptsExhausted(attempts) {
				s.broadcast(ctx, LiveStatusError, sdkErr)
				return
			}
			s.broadcast(ctx, LiveStatusReconnecting, sdkErr)
			liveSleep(ctx, s.cfg.backoff(sdkErr, attempts, base))
			attempts++
			continue
		}
		if tooLarge == nil {
			attempts = 0
		}
		s.mu.Lock()
		if ctx.Err() == nil {
			s.openedLocked(sent.resumed, tooLarge)
		}
		s.unlockAndDispatch()
		out := s.consume(ctx, attemptCtx, attemptCancel, resp, resyncs)
		s.mu.Lock()
		if ctx.Err() == nil {
			s.sid = ""
		}
		s.mu.Unlock()
		resp.Body.Close()
		attemptCancel()
		if ctx.Err() != nil || out.kind == liveOutcomeAborted {
			return
		}
		if out.verified {
			reauthed = false
		}
		if out.tooLarge {
			tooLarge = out.err
		} else if out.applied {
			tooLarge = nil
			attempts = 0
		}
		if out.kind == liveOutcomeTerminal {
			if out.err == nil || out.err.Status != http.StatusUnauthorized || reauthed || !s.t.refreshToken(ctx) || ctx.Err() != nil {
				s.broadcast(ctx, out.status, out.err)
				return
			}
			reauthed = true
			s.broadcast(ctx, LiveStatusReconnecting, out.err)
			liveSleep(ctx, streamBackoff(0, base, s.cfg.maxDelay))
			continue
		}
		if out.verified {
			resyncs = 0
		}
		if out.kind == liveOutcomeResync {
			resyncs++
			continue
		}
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

func (s *LiveSession) consume(ctx, attemptCtx context.Context, attemptCancel context.CancelFunc, resp *http.Response, resyncs int) liveOutcome {
	if rtNullBody(resp) {
		err := NewSdkError(KindParse, CodeInvalidEventStream, "The live stream response had no body.", resp.StatusCode, nil)
		return liveOutcome{kind: liveOutcomeEnded, err: err}
	}
	parser := sseParser{lazy: true, maxLength: s.cfg.maxEvent}
	guard := newSSEIdleGuard(s.cfg.idle, attemptCancel)
	defer guard.disarm()
	verified, applied := false, false
	var retry time.Duration
	hasRetry := false
	var outcome, pending *liveOutcome
	var due atomic.Bool
	var resyncTimer *time.Timer
	defer func() {
		if resyncTimer != nil {
			resyncTimer.Stop()
		}
	}()
	pumpErr := pumpSSE(attemptCtx, resp.Body, &parser, guard, func(ev sseEvent) bool {
		if ev.HasRetry {
			retry, hasRetry = ev.Retry, true
		}
		s.mu.Lock()
		if ctx.Err() != nil {
			s.mu.Unlock()
			return false
		}
		out, clean, frame := s.eventLocked(ev.Event, parser.eventData(&ev), retry, hasRetry)
		s.unlockAndDispatch()
		if clean {
			verified = true
		}
		if frame {
			applied = true
		}
		if out == nil || pending != nil && out.kind == liveOutcomeResync {
			return true
		}
		if out.kind == liveOutcomeResync && resyncs > 0 && !verified {
			pending = out
			resyncTimer = time.AfterFunc(s.cfg.backoff(nil, min(resyncs-1, 16), s.cfg.baseDelay), func() {
				due.Store(true)
				attemptCancel()
			})
			return true
		}
		outcome = out
		return false
	})
	if outcome != nil {
		outcome.verified = verified
		outcome.applied = applied
		return *outcome
	}
	if ctx.Err() != nil {
		return liveOutcome{kind: liveOutcomeAborted}
	}
	if errors.Is(pumpErr, errSSEOverflow) {
		s.mu.Lock()
		if ctx.Err() == nil {
			for _, e := range s.entries {
				e.resume = false
				e.store.Invalidate()
			}
		}
		s.mu.Unlock()
		return liveOutcome{kind: liveOutcomeEnded, err: liveEventTooLargeError(parser.limit()), verified: verified, applied: applied, tooLarge: true}
	}
	if due.Load() {
		pending.verified = verified
		pending.applied = applied
		return *pending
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
	return liveOutcome{kind: liveOutcomeEnded, err: err, verified: verified, applied: applied, retry: retry}
}

func (s *LiveSession) eventLocked(event string, data []byte, retry time.Duration, hasRetry bool) (*liveOutcome, bool, bool) {
	switch event {
	case "live":
		head, queries, ok := parseLiveFrame(data, s.storeFor)
		var resync []*liveEntry
		if !ok {
			resync = make([]*liveEntry, 0, len(s.entries))
			for _, e := range s.entries {
				resync = append(resync, e)
			}
		} else {
			if head.sid != "" {
				s.sid = head.sid
			}
			resync = s.applyLocked(&head, queries)
		}
		if len(resync) == 0 {
			return nil, !s.divergedLocked(), true
		}
		for _, e := range resync {
			e.resume = false
			e.store.Invalidate()
		}
		return &liveOutcome{kind: liveOutcomeResync}, false, ok
	case "error":
		wire := parseWireError(data)
		if wire.Q != "" {
			if e := s.entries[wire.Q]; e != nil && e.invalid == nil {
				e.failed = liveWireError(wire, string(data))
				e.excluded = !wire.Retryable
				e.resume = false
				e.store.SetStatus(LiveStatusError, e.failed)
				e.touched = true
				s.layer.observeLocked()
			}
			return nil, false, false
		}
		err := liveWireError(wire, string(data))
		if wire.Retryable {
			return &liveOutcome{kind: liveOutcomeEnded, err: err, retry: retry}, false, false
		}
		return &liveOutcome{kind: liveOutcomeTerminal, status: LiveStatusError, err: err}, false, false
	case "revoked":
		reason := parseWireReason(data, "revoked").Reason
		err := NewSdkError(KindHTTP, reason, "The live stream was revoked ("+reason+").", 401, nil)
		return &liveOutcome{kind: liveOutcomeTerminal, status: LiveStatusError, err: err}, false, false
	case "closed":
		reason := parseWireReason(data, "closed").Reason
		err := NewSdkError(KindHTTP, reason, "The live stream was closed ("+reason+").", 404, nil)
		return &liveOutcome{kind: liveOutcomeTerminal, status: LiveStatusClosed, err: err}, false, false
	case "shutdown":
		reason := parseWireReason(data, "shutdown").Reason
		err := NewSdkError(KindNetwork, CodeServerShuttingDown, "The server is shutting down ("+reason+").", 0, nil)
		wait := liveShutdownRetry
		if hasRetry {
			wait = retry
		}
		return &liveOutcome{kind: liveOutcomeEnded, err: err, retry: wait, shutdown: true}, false, false
	}
	return nil, false, false
}

func (s *LiveSession) applyLocked(head *liveFrameHead, queries []liveFrameQuery) []*liveEntry {
	s.watermark = head.w
	s.status = LiveStatusLive
	s.err = nil
	var resync []*liveEntry
	for _, q := range queries {
		e := s.entries[q.name]
		if e == nil || e.invalid != nil {
			continue
		}
		verify := s.cfg.verify && e.store.Kind() != LiveKindAggregate
		pos := head.position(q.name)
		outcome := liveApplyWire(e.store, q.raw, q.wire, pos, verify, e.diverged)
		switch outcome {
		case liveDeltaResync:
			e.live = false
			resync = append(resync, e)
			continue
		case liveDeltaDigest:
			e.live = false
			e.diverged = true
			e.failed = nil
			e.store.SetStatus(LiveStatusReconnecting, liveDigestError(e.store.Name()))
			e.touched = true
			resync = append(resync, e)
			continue
		}
		e.diverged = false
		e.touched = true
		e.failed = nil
		e.live = true
		e.resume = true
		e.store.SetStatus(LiveStatusLive, nil)
	}
	for name, e := range s.entries {
		if e.invalid == nil && e.live && e.failed == nil {
			e.pos = head.position(name)
		}
	}
	s.layer.observeLocked()
	return resync
}

func (s *LiveSession) refreshTouchedLocked() {
	for _, e := range s.entries {
		if e.touched {
			e.touched = false
			e.store.Refresh()
		}
	}
}

func (s *LiveSession) divergedLocked() bool {
	for _, e := range s.entries {
		if e.diverged {
			return true
		}
	}
	return false
}

func (s *LiveSession) storeFor(name string) *liveStore {
	if e := s.entries[name]; e != nil && e.invalid == nil {
		return e.store
	}
	return nil
}

func liveApplyWire(store *liveStore, raw json.RawMessage, w *deltaWire, at *LiveWatermark, verify, diverged bool) liveDeltaOutcome {
	if store.Closed() {
		return liveDeltaApplied
	}
	if w == nil {
		var ok bool
		if w, ok = decodeDeltaWire(raw); !ok {
			store.Invalidate()
			return liveDeltaResync
		}
	}
	if diverged && verify && w.D == "" && !bool(w.Reset) {
		return liveDeltaResync
	}
	return store.applyWire(w, at, verify)
}
