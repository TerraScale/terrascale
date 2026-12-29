package terrascale

import (
	"bytes"
	"context"
	"fmt"
	"sync"
)

const maxInFlightStaleRetries = 8

type inFlightCall struct {
	epoch     uint64
	key       string
	done      chan struct{}
	val       []byte
	err       error
	waiters   int
	cancelled bool
	cancel    context.CancelFunc
}

type inFlightReads struct {
	mu      sync.Mutex
	epoch   uint64
	pending map[string]*inFlightCall
	diag    *readDiagnostics
}

func newInFlightReads(diag *readDiagnostics) *inFlightReads {
	return &inFlightReads{
		pending: make(map[string]*inFlightCall),
		diag:    diag,
	}
}

func (r *inFlightReads) invalidate() {
	if r == nil {
		return
	}
	r.mu.Lock()
	r.epoch++
	cancels := make([]context.CancelFunc, 0, len(r.pending))
	for k, call := range r.pending {
		delete(r.pending, k)
		if !call.cancelled {
			call.cancelled = true
			cancels = append(cancels, call.cancel)
		}
	}
	r.mu.Unlock()
	for _, cancel := range cancels {
		cancel()
	}
}

func (r *inFlightReads) currentEpoch() uint64 {
	if r == nil {
		return 0
	}
	r.mu.Lock()
	epoch := r.epoch
	r.mu.Unlock()
	return epoch
}

func (r *inFlightReads) do(ctx context.Context, key string, fn func(context.Context) ([]byte, error)) ([]byte, error) {
	if ctx == nil {
		ctx = context.Background()
	}
	if err := ctx.Err(); err != nil {
		return nil, contextError(ctx, err)
	}
	if r == nil {
		val, err := fn(ctx)
		if err != nil {
			return nil, err
		}
		return bytes.Clone(val), nil
	}

	for attempt := 0; attempt <= maxInFlightStaleRetries; attempt++ {
		if err := ctx.Err(); err != nil {
			return nil, contextError(ctx, err)
		}
		call, joined := r.acquire(ctx, key, fn)
		if joined && r.diag != nil {
			r.diag.recordCoalesced("in_flight", key, 1)
		}
		select {
		case <-call.done:
			r.mu.Lock()
			stale := call.epoch != r.epoch
			val := call.val
			err := call.err
			r.mu.Unlock()
			if stale {
				continue
			}
			if err != nil {
				return nil, err
			}
			return bytes.Clone(val), nil
		case <-ctx.Done():
			r.releaseWaiter(key, call)
			return nil, contextError(ctx, ctx.Err())
		}
	}
	return nil, abortedError(context.Canceled)
}

func (r *inFlightReads) acquire(ctx context.Context, key string, fn func(context.Context) ([]byte, error)) (*inFlightCall, bool) {
	r.mu.Lock()
	if existing := r.pending[key]; existing != nil && existing.epoch == r.epoch && !existing.cancelled {
		existing.waiters++
		r.mu.Unlock()
		return existing, true
	}
	callCtx, cancel := context.WithCancel(context.WithoutCancel(ctx))
	call := &inFlightCall{
		epoch:   r.epoch,
		key:     key,
		done:    make(chan struct{}),
		waiters: 1,
		cancel:  cancel,
	}
	r.pending[key] = call
	r.mu.Unlock()

	go r.run(callCtx, call, fn)
	return call, false
}

func (r *inFlightReads) run(callCtx context.Context, call *inFlightCall, fn func(context.Context) ([]byte, error)) {
	var (
		val []byte
		err error
	)
	func() {
		defer func() {
			if rec := recover(); rec != nil {
				err = NewSdkError(KindInvalid, CodeCallbackPanicked, fmt.Sprintf("in-flight read callback panicked: %v", rec), 0, nil)
			}
		}()
		val, err = fn(callCtx)
	}()

	r.mu.Lock()
	call.val = val
	call.err = err
	if r.pending[call.key] == call {
		delete(r.pending, call.key)
	}
	call.cancelled = true
	cancel := call.cancel
	close(call.done)
	r.mu.Unlock()
	cancel()
}

func (r *inFlightReads) releaseWaiter(key string, call *inFlightCall) {
	r.mu.Lock()
	call.waiters--
	var cancel context.CancelFunc
	if call.waiters == 0 {
		if r.pending[key] == call {
			delete(r.pending, key)
		}
		if !call.cancelled {
			call.cancelled = true
			cancel = call.cancel
		}
	}
	r.mu.Unlock()
	if cancel != nil {
		cancel()
	}
}
