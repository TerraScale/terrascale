package terrascale

import (
	"context"
	"io"
	"math/rand/v2"
	"net/http"
	"net/http/httptrace"
	"sync"
	"sync/atomic"
	"time"
)

const (
	DefaultMaxAttempts     = 3
	DefaultProgressTimeout = 60 * time.Second
	retryBaseDelay         = 100 * time.Millisecond
	retryMaxDelay          = 2 * time.Second
	retryAfterLimit        = 5 * time.Second
)

func retryDelay(attempt int) time.Duration {
	ceiling := retryMaxDelay
	if shift := attempt - 1; shift >= 0 && shift < 5 {
		ceiling = min(retryBaseDelay<<shift, retryMaxDelay)
	}
	return time.Duration(rand.Int64N(int64(ceiling) + 1))
}

func (r *reqCtl) retryWait(err *SdkError, attempt int, replayable, fallback bool) (time.Duration, bool) {
	if attempt >= r.attempts || !replayable || r.ctx.Err() != nil {
		return 0, false
	}
	if !err.Retryable() && (!fallback || err.OutcomeUnknown || neverRetryable(err.Code) || outcomeUnconfirmed(err.Code)) {
		return 0, false
	}
	var delay time.Duration
	if !fallback {
		delay = retryDelay(attempt)
	}
	if err.HasRetryAfter {
		after := time.Duration(err.RetryAfterSeconds) * time.Second
		if after > retryAfterLimit {
			return 0, false
		}
		delay = max(delay, after)
	}
	end := time.Now().Add(delay)
	if !r.deadline.IsZero() && !end.Before(r.deadline) {
		return 0, false
	}
	if dl, ok := r.parent.Deadline(); ok && !end.Before(dl) {
		return 0, false
	}
	return delay, true
}

func (r *reqCtl) sleep(d time.Duration) error {
	timer := time.NewTimer(d)
	defer timer.Stop()
	select {
	case <-r.ctx.Done():
		return r.ctx.Err()
	case <-timer.C:
		return nil
	}
}

type connProbe struct {
	asked atomic.Bool
	got   atomic.Bool
}

func (p *connProbe) attach(ctx context.Context) context.Context {
	return httptrace.WithClientTrace(ctx, &httptrace.ClientTrace{
		GetConn: func(string) { p.asked.Store(true) },
		GotConn: func(httptrace.GotConnInfo) { p.got.Store(true) },
	})
}

func (p *connProbe) unreached() bool {
	return p != nil && p.asked.Load() && !p.got.Load()
}

func attemptRequest(req *http.Request, attempt int, idempotent bool) (*http.Request, *connProbe, error) {
	if idempotent && attempt == 1 {
		return req, nil, nil
	}
	ctx := req.Context()
	var probe *connProbe
	if !idempotent {
		probe = &connProbe{}
		ctx = probe.attach(ctx)
	}
	out := req.WithContext(ctx)
	if attempt > 1 && req.GetBody != nil {
		body, err := req.GetBody()
		if err != nil {
			return nil, nil, err
		}
		out.Body = body
	}
	return out, probe, nil
}

func replayable(req *http.Request) bool {
	return req.Body == nil || req.Body == http.NoBody || req.GetBody != nil
}

type progressWatch struct {
	limit  time.Duration
	origin time.Time
	last   atomic.Int64
	cancel context.CancelCauseFunc
	mu     sync.Mutex
	timer  *time.Timer
	done   bool
}

func newProgressWatch(limit time.Duration, cancel context.CancelCauseFunc) *progressWatch {
	w := &progressWatch{limit: limit, origin: time.Now(), cancel: cancel}
	w.mu.Lock()
	w.timer = time.AfterFunc(limit, w.check)
	w.mu.Unlock()
	return w
}

func (w *progressWatch) touch() {
	w.last.Store(int64(time.Since(w.origin)))
}

func (w *progressWatch) check() {
	w.mu.Lock()
	defer w.mu.Unlock()
	if w.done {
		return
	}
	idle := time.Since(w.origin) - time.Duration(w.last.Load())
	if idle >= w.limit {
		w.done = true
		w.cancel(errNoProgress)
		return
	}
	w.timer.Reset(w.limit - idle)
}

func (w *progressWatch) stop() {
	w.mu.Lock()
	w.done = true
	w.timer.Stop()
	w.mu.Unlock()
}

func (w *progressWatch) wrap(body io.ReadCloser) io.ReadCloser {
	if body == nil || body == http.NoBody {
		return body
	}
	return &progressBody{ReadCloser: body, w: w}
}

func (w *progressWatch) wrapRequest(req *http.Request) {
	if req.Body == nil || req.Body == http.NoBody {
		return
	}
	req.Body = w.wrap(req.Body)
	if getBody := req.GetBody; getBody != nil {
		req.GetBody = func() (io.ReadCloser, error) {
			body, err := getBody()
			if err != nil {
				return nil, err
			}
			return w.wrap(body), nil
		}
	}
}

type progressBody struct {
	io.ReadCloser
	w *progressWatch
}

func (b *progressBody) Read(p []byte) (int, error) {
	n, err := b.ReadCloser.Read(p)
	if n > 0 {
		b.w.touch()
	}
	return n, err
}
