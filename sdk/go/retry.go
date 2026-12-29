package terrascale

import (
	"context"
	"errors"
	"io"
	"math/rand/v2"
	"net/http"
	"net/http/httptrace"
	"sync"
	"sync/atomic"
	"syscall"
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

func (r *reqCtl) retryWait(err *SdkError, attempt int, replayable, fallback, socketReset bool) (time.Duration, bool) {
	if attempt >= r.attempts || !replayable || r.ctx.Err() != nil {
		return 0, false
	}
	if !err.Retryable() && (!fallback || err.OutcomeUnknown || neverRetryable(err.Code)) {
		return 0, false
	}
	var delay time.Duration
	if !fallback && !(socketReset && attempt == 1) {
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

func (r *reqCtl) canRetryNow() bool {
	if r.ctx.Err() != nil || r.parent.Err() != nil {
		return false
	}
	now := time.Now()
	if !r.deadline.IsZero() && !now.Before(r.deadline) {
		return false
	}
	if dl, ok := r.parent.Deadline(); ok && !now.Before(dl) {
		return false
	}
	return true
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
	asked  atomic.Bool
	got    atomic.Bool
	reused atomic.Bool
	trace  httptrace.ClientTrace
}

var connProbePool = sync.Pool{
	New: func() any {
		p := &connProbe{}
		p.trace = httptrace.ClientTrace{
			GetConn: p.onGetConn,
			GotConn: p.onGotConn,
		}
		return p
	},
}

func (p *connProbe) onGetConn(string) { p.asked.Store(true) }

func (p *connProbe) onGotConn(info httptrace.GotConnInfo) {
	p.got.Store(true)
	if info.Reused {
		p.reused.Store(true)
	}
}

func getConnProbe() *connProbe {
	p := connProbePool.Get().(*connProbe)
	p.asked.Store(false)
	p.got.Store(false)
	p.reused.Store(false)
	return p
}

func putConnProbe(p *connProbe) {
	if p != nil {
		connProbePool.Put(p)
	}
}

func (p *connProbe) attach(ctx context.Context) context.Context {
	return httptrace.WithClientTrace(ctx, &p.trace)
}

func (p *connProbe) unreached() bool {
	return p != nil && p.asked.Load() && !p.got.Load()
}

func (p *connProbe) connReused() bool {
	return p != nil && p.reused.Load()
}

func isSocketReset(err error, reused bool) bool {
	if err == nil {
		return false
	}
	if errors.Is(err, syscall.ECONNRESET) {
		return true
	}
	if reused && (errors.Is(err, io.EOF) || errors.Is(err, io.ErrUnexpectedEOF)) {
		return true
	}
	return false
}

func attemptRequest(req *http.Request, attempt int, idempotent, atomicWrite, writeCall bool) (*http.Request, *connProbe, error) {
	needProbe := !idempotent || atomicWrite || (attempt == 1 && !writeCall)
	var probe *connProbe
	out := req
	if needProbe {
		probe = getConnProbe()
		out = req.WithContext(probe.attach(req.Context()))
	}
	if attempt > 1 && req.GetBody != nil {
		body, err := req.GetBody()
		if err != nil {
			putConnProbe(probe)
			return nil, nil, err
		}
		if out == req {
			cp := *req
			out = &cp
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
	last   atomic.Int64
	cancel context.CancelCauseFunc
	mu     sync.Mutex
	timer  *time.Timer
	done   bool
}

func newProgressWatch(limit time.Duration, cancel context.CancelCauseFunc) *progressWatch {
	w := &progressWatch{limit: limit, cancel: cancel}
	w.last.Store(time.Now().UnixNano())
	w.mu.Lock()
	w.timer = time.AfterFunc(limit, w.check)
	w.mu.Unlock()
	return w
}

func (w *progressWatch) touch() {
	w.last.Store(time.Now().UnixNano())
}

func (w *progressWatch) reset() {
	w.mu.Lock()
	if w.done {
		w.mu.Unlock()
		return
	}
	w.last.Store(time.Now().UnixNano())
	w.timer.Reset(w.limit)
	w.mu.Unlock()
}

func (w *progressWatch) check() {
	w.mu.Lock()
	defer w.mu.Unlock()
	if w.done {
		return
	}
	idle := time.Duration(time.Now().UnixNano() - w.last.Load())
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
