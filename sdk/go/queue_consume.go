package terrascale

import (
	"context"
	"strings"
	"sync"
	"sync/atomic"
	"time"
	"unicode/utf8"
)

const (
	DefaultConsumeBatch     = 10
	DefaultConsumeWait      = 20 * time.Second
	maxConsumeAckInFlight   = 10
	maxConsumeReceivers     = 12
	maxConsumeAhead         = 4000
	consumeAheadTime        = 500 * time.Millisecond
	consumeAckBatch         = 100
	maxConsumeRenewInFlight = 8
	minConsumeRenewInterval = 500 * time.Millisecond
)

type QueueHandler func(ctx context.Context, delivery *QueueDelivery) error

type ConsumeOptions struct {
	Batch               int
	Concurrency         int
	Wait                time.Duration
	Visibility          time.Duration
	RetryDelay          func(delivery *QueueDelivery, err error) time.Duration
	OnError             func(err error)
	DisableLeaseRenewal bool
}

type queuedDelivery struct {
	delivery QueueDelivery
	lease    *trackedLease
}

type leaseContext struct {
	parent context.Context
	entry  *trackedLease
	mu     sync.Mutex
	done   chan struct{}
	closed bool
	stop   func() bool
}

func (l *leaseContext) Deadline() (time.Time, bool) {
	return l.parent.Deadline()
}

func (l *leaseContext) Value(key any) any {
	return l.parent.Value(key)
}

func (l *leaseContext) Err() error {
	if l.entry.lost.Load() {
		return context.Canceled
	}
	return l.parent.Err()
}

func (l *leaseContext) Done() <-chan struct{} {
	l.mu.Lock()
	if l.done == nil {
		ch := make(chan struct{})
		l.done = ch
		if l.entry.lost.Load() || l.parent.Err() != nil {
			l.closed = true
			close(ch)
		} else {
			l.stop = context.AfterFunc(l.parent, l.fire)
		}
	}
	ch := l.done
	l.mu.Unlock()
	return ch
}

func (l *leaseContext) fire() {
	l.mu.Lock()
	if !l.closed && l.done != nil {
		l.closed = true
		close(l.done)
	}
	l.mu.Unlock()
}

func (l *leaseContext) release() {
	l.mu.Lock()
	stop := l.stop
	l.stop = nil
	l.mu.Unlock()
	if stop != nil {
		stop()
	}
}

type trackedLease struct {
	id      string
	lease   string
	renewAt time.Time
	cancel  func()
	lost    atomic.Bool
	done    bool
}

type leaseTracker struct {
	q         *NativeQueue
	vis       time.Duration
	hasVis    bool
	interval  time.Duration
	onError   func(error)
	mu        sync.Mutex
	entries   map[*trackedLease]struct{}
	wake      chan struct{}
	stop      chan struct{}
	cancelExt context.CancelFunc
	wg        sync.WaitGroup
}

func newLeaseTracker(q *NativeQueue, vis time.Duration, onError func(error)) *leaseTracker {
	hasVis := vis > 0
	if vis == 0 {
		vis = DefaultQueueVisibility
	}
	return &leaseTracker{
		q:        q,
		vis:      vis,
		hasVis:   hasVis,
		interval: max(vis/2, minConsumeRenewInterval),
		onError:  onError,
		entries:  make(map[*trackedLease]struct{}),
		wake:     make(chan struct{}, 1),
		stop:     make(chan struct{}),
	}
}

func (lt *leaseTracker) start(ctx context.Context) {
	baseCtx, cancel := context.WithCancel(context.WithoutCancel(ctx))
	lt.cancelExt = cancel
	lt.wg.Add(1)
	go lt.run(baseCtx)
}

func (lt *leaseTracker) close() {
	close(lt.stop)
	if lt.cancelExt != nil {
		lt.cancelExt()
	}
	lt.wg.Wait()
}

func (lt *leaseTracker) initialInterval(expiresAt string, now time.Time) time.Duration {
	interval := lt.interval
	if !lt.hasVis && expiresAt != "" {
		if exp, err := time.Parse(time.RFC3339Nano, expiresAt); err == nil {
			half := exp.Sub(now) / 2
			if half > 0 {
				interval = min(interval, max(half, minConsumeRenewInterval))
			}
		}
	}
	return interval
}

func (lt *leaseTracker) track(id, lease, expiresAt string) *trackedLease {
	now := time.Now()
	e := &trackedLease{
		id:      id,
		lease:   lease,
		renewAt: now.Add(lt.initialInterval(expiresAt, now)),
	}
	lt.mu.Lock()
	wasEmpty := len(lt.entries) == 0
	lt.entries[e] = struct{}{}
	lt.mu.Unlock()
	if wasEmpty {
		select {
		case lt.wake <- struct{}{}:
		default:
		}
	}
	return e
}

func (lt *leaseTracker) attachCancel(e *trackedLease, cancel func()) bool {
	if e == nil {
		return true
	}
	lt.mu.Lock()
	if e.lost.Load() {
		lt.mu.Unlock()
		cancel()
		return false
	}
	e.cancel = cancel
	lt.mu.Unlock()
	return true
}

func (lt *leaseTracker) untrack(e *trackedLease) bool {
	if e == nil {
		return false
	}
	lt.mu.Lock()
	e.done = true
	e.cancel = nil
	delete(lt.entries, e)
	lost := e.lost.Load()
	lt.mu.Unlock()
	return lost
}

func (lt *leaseTracker) extendOne(baseCtx context.Context, e *trackedLease) {
	extCtx, done := context.WithTimeout(baseCtx, DefaultTimeout)
	var vis time.Duration
	if lt.hasVis {
		vis = lt.vis
	}
	res, err := lt.q.Extend(extCtx, e.id, e.lease, vis)
	done()
	if err == nil {
		now := time.Now()
		var exp string
		if res != nil {
			exp = res.ExpiresAt
		}
		next := now.Add(lt.initialInterval(exp, now))
		lt.mu.Lock()
		if !e.done {
			e.renewAt = next
		}
		lt.mu.Unlock()
		return
	}
	if baseCtx.Err() != nil {
		return
	}
	if ErrorCode(err) == CodeLeaseLost {
		lt.mu.Lock()
		e.lost.Store(true)
		cancel := e.cancel
		delete(lt.entries, e)
		lt.mu.Unlock()
		if cancel != nil {
			cancel()
		}
		if lt.onError != nil {
			lt.onError(err)
		}
		return
	}
	lt.mu.Lock()
	if !e.done {
		e.renewAt = time.Now().Add(min(lt.interval/4, time.Second))
	}
	lt.mu.Unlock()
	if lt.onError != nil {
		lt.onError(err)
	}
}

func (lt *leaseTracker) run(baseCtx context.Context) {
	defer lt.wg.Done()
	timer := time.NewTimer(lt.interval)
	defer timer.Stop()
	var due []*trackedLease
	for {
		lt.mu.Lock()
		var earliest time.Time
		now := time.Now()
		due = due[:0]
		for e := range lt.entries {
			if e.done || e.lost.Load() {
				continue
			}
			if !e.renewAt.After(now) {
				due = append(due, e)
				continue
			}
			if earliest.IsZero() || e.renewAt.Before(earliest) {
				earliest = e.renewAt
			}
		}
		lt.mu.Unlock()

		if len(due) == 1 {
			select {
			case <-lt.stop:
				return
			default:
			}
			lt.extendOne(baseCtx, due[0])
			continue
		}
		if len(due) > 1 {
			workers := min(len(due), maxConsumeRenewInFlight)
			ch := make(chan *trackedLease, len(due))
			for _, e := range due {
				ch <- e
			}
			close(ch)
			var rwg sync.WaitGroup
			for range workers {
				rwg.Add(1)
				go func() {
					defer rwg.Done()
					for e := range ch {
						select {
						case <-lt.stop:
							return
						default:
						}
						lt.extendOne(baseCtx, e)
					}
				}()
			}
			rwg.Wait()
			continue
		}

		wait := lt.interval
		if !earliest.IsZero() {
			wait = max(time.Until(earliest), time.Millisecond)
		}
		if !timer.Stop() {
			select {
			case <-timer.C:
			default:
			}
		}
		timer.Reset(wait)
		select {
		case <-lt.stop:
			return
		case <-lt.wake:
		case <-timer.C:
		}
	}
}

type consumer struct {
	q            *NativeQueue
	handler      QueueHandler
	batch        int
	concurrency  int
	wait         time.Duration
	vis          time.Duration
	retry        func(*QueueDelivery, error) time.Duration
	onError      func(error)
	renew        bool
	tracker      *leaseTracker
	base         int
	ceiling      int
	pending      atomic.Int64
	handlerNanos atomic.Int64
	backlog      atomic.Bool
	backlogGen   atomic.Uint64
	wakeRecv     chan struct{}
	wakeExtra    chan struct{}
	jobs         chan queuedDelivery
	acks         chan AckMessage
	ackWG        sync.WaitGroup
	workerWG     sync.WaitGroup
}

func (q *NativeQueue) Consume(ctx context.Context, handler QueueHandler, opts *ConsumeOptions) error {
	if q.err != nil {
		return q.err
	}
	if handler == nil {
		return validationError("Consume requires a handler.")
	}
	c := &consumer{q: q, handler: handler, batch: DefaultConsumeBatch, wait: DefaultConsumeWait, renew: true}
	concurrency := 0
	fixed := false
	if opts != nil {
		if opts.Batch < 0 || opts.Batch > MaxQueueReceiveLimit {
			return validationError("Batch must be between 1 and 100.")
		}
		if opts.Batch > 0 {
			c.batch = opts.Batch
			fixed = true
		}
		if opts.Wait < 0 || opts.Wait > MaxQueueWait {
			return validationError("wait must be between 0 and 30s.")
		}
		if opts.Wait > 0 {
			c.wait = opts.Wait
		}
		if opts.Visibility != 0 {
			if _, err := visibilitySeconds(opts.Visibility); err != nil {
				return err
			}
			c.vis = opts.Visibility
		}
		concurrency = opts.Concurrency
		c.retry = opts.RetryDelay
		c.onError = opts.OnError
		c.renew = !opts.DisableLeaseRenewal
	}
	if concurrency <= 0 {
		concurrency = c.batch
	}
	c.concurrency = concurrency
	if fixed {
		c.base = max(concurrency+c.batch, c.batch*2)
		c.ceiling = c.base
	} else {
		c.batch = MaxQueueReceiveLimit
		c.base = concurrency + min(concurrency, MaxQueueReceiveLimit)
		c.ceiling = max(c.base, maxConsumeAhead)
	}
	c.wakeRecv = make(chan struct{}, 1)
	c.wakeExtra = make(chan struct{}, maxConsumeReceivers-1)
	c.jobs = make(chan queuedDelivery, c.ceiling)
	c.acks = make(chan AckMessage, max(c.ceiling*2, MaxQueueBatchMessages))
	if c.renew {
		c.tracker = newLeaseTracker(q, c.vis, c.report)
		c.tracker.start(ctx)
		defer c.tracker.close()
	}
	c.ackWG.Add(1)
	go c.runAcker(context.WithoutCancel(ctx))
	for range concurrency {
		c.workerWG.Add(1)
		go c.runWorker(ctx)
	}
	var recvErr error
	var errOnce sync.Once
	var recvWG sync.WaitGroup
	rctx, cancelRecv := context.WithCancel(ctx)
	for i := range maxConsumeReceivers {
		recvWG.Add(1)
		go func() {
			defer recvWG.Done()
			if err := c.runReceiver(rctx, i > 0); err != nil {
				errOnce.Do(func() {
					recvErr = err
					cancelRecv()
				})
			}
		}()
	}
	recvWG.Wait()
	cancelRecv()
	close(c.jobs)
	c.workerWG.Wait()
	close(c.acks)
	c.ackWG.Wait()
	return recvErr
}

func (c *consumer) capacity() int {
	spent := c.handlerNanos.Load()
	if spent <= 0 || c.ceiling == c.base {
		return c.base
	}
	ahead := int64(c.concurrency) * int64(consumeAheadTime) / spent
	return int(min(max(ahead, int64(c.base)), int64(c.ceiling)))
}

func (c *consumer) reserveSlots() int {
	for {
		held := int(c.pending.Load())
		capacity := c.capacity()
		take := min(c.batch, capacity-held)
		if take <= 0 || (held > 0 && take < min(c.batch, (capacity+1)/2)) {
			return 0
		}
		if c.pending.CompareAndSwap(int64(held), int64(held+take)) {
			return take
		}
	}
}

func (c *consumer) wake() {
	select {
	case c.wakeRecv <- struct{}{}:
	default:
	}
	if c.backlog.Load() {
		select {
		case c.wakeExtra <- struct{}{}:
		default:
		}
	}
}

func (c *consumer) releaseSlots(n int) {
	if n <= 0 {
		return
	}
	c.pending.Add(int64(-n))
	c.wake()
}

func (c *consumer) runReceiver(ctx context.Context, extra bool) error {
	failures := 0
	wait, wake := c.wait, c.wakeRecv
	if extra {
		wait, wake = 0, c.wakeExtra
	}
	for {
		if ctx.Err() != nil {
			return nil
		}
		reqLimit := 0
		if !extra || c.backlog.Load() {
			reqLimit = c.reserveSlots()
		}
		if reqLimit <= 0 {
			select {
			case <-ctx.Done():
				return nil
			case <-wake:
			}
			continue
		}
		gen := c.backlogGen.Load()
		deliveries, err := c.q.Receive(ctx, &ReceiveOptions{Limit: &reqLimit, Wait: wait, Visibility: c.vis})
		if err != nil {
			if c.backlogGen.Load() == gen {
				c.backlog.Store(false)
			}
			c.releaseSlots(reqLimit)
			if ctx.Err() != nil {
				return nil
			}
			if !isConsumeReceiveRetryable(err) {
				return err
			}
			c.report(err)
			failures++
			if !sleepContext(ctx, consumeBackoff(failures, err)) {
				return nil
			}
			continue
		}
		failures = 0
		if len(deliveries) == reqLimit {
			c.backlogGen.Add(1)
			c.backlog.Store(true)
			c.wake()
		} else if c.backlogGen.Load() == gen {
			c.backlog.Store(false)
		}
		if unused := reqLimit - len(deliveries); unused > 0 {
			c.releaseSlots(unused)
		}
		if len(deliveries) == 0 {
			continue
		}
		for i := range deliveries {
			if ctx.Err() != nil {
				if rem := len(deliveries) - i; rem > 0 {
					c.releaseSlots(rem)
				}
				return nil
			}
			d := deliveries[i]
			var entry *trackedLease
			if c.tracker != nil {
				entry = c.tracker.track(d.ID, d.Lease, d.ExpiresAt)
			}
			item := queuedDelivery{delivery: d, lease: entry}
			select {
			case c.jobs <- item:
			case <-ctx.Done():
				c.doneOne()
				if c.tracker != nil {
					c.tracker.untrack(entry)
				}
				if rem := len(deliveries) - i - 1; rem > 0 {
					c.releaseSlots(rem)
				}
				return nil
			}
		}
	}
}

func (c *consumer) runWorker(ctx context.Context) {
	defer c.workerWG.Done()
	for item := range c.jobs {
		if ctx.Err() != nil {
			c.doneOne()
			if c.tracker != nil {
				c.tracker.untrack(item.lease)
			}
			continue
		}
		c.process(ctx, &item)
	}
}

func (c *consumer) doneOne() {
	c.pending.Add(-1)
	c.wake()
}

func (c *consumer) observe(spent time.Duration) {
	sample := max(int64(spent), 1)
	for {
		last := c.handlerNanos.Load()
		next := sample
		if last > 0 && sample < last {
			next = max(last-(last-sample)/8, 1)
		} else if last > 0 {
			next = last + (sample-last+1)/2
		}
		if c.handlerNanos.CompareAndSwap(last, next) {
			return
		}
	}
}

func (c *consumer) process(ctx context.Context, item *queuedDelivery) {
	delivery := &item.delivery
	if item.lease != nil && item.lease.lost.Load() {
		c.doneOne()
		c.tracker.untrack(item.lease)
		return
	}
	hctx := ctx
	var lctx *leaseContext
	if c.tracker != nil {
		lctx = &leaseContext{parent: ctx, entry: item.lease}
		if !c.tracker.attachCancel(item.lease, lctx.fire) {
			lctx.release()
			c.doneOne()
			c.tracker.untrack(item.lease)
			return
		}
		hctx = lctx
	}
	started := time.Now()
	err := c.invoke(hctx, delivery)
	c.observe(time.Since(started))
	if lctx != nil {
		lctx.release()
	}
	lost := c.tracker != nil && c.tracker.untrack(item.lease)
	if lost {
		c.doneOne()
		return
	}
	if err == nil {
		c.doneOne()
		c.acks <- AckMessage{ID: delivery.ID, Lease: delivery.Lease}
		return
	}
	c.doneOne()
	c.report(err)
	var delay time.Duration
	if c.retry != nil {
		delay = max(c.retry(delivery, err), 0)
	}
	settle, done := context.WithTimeout(context.WithoutCancel(ctx), DefaultTimeout)
	_, retryErr := c.q.Retry(settle, delivery.ID, delivery.Lease, delay, truncateNativeQueueError(err.Error()))
	done()
	if retryErr != nil {
		c.report(retryErr)
	}
}

func (c *consumer) runAcker(baseCtx context.Context) {
	defer c.ackWG.Done()
	sem := make(chan struct{}, maxConsumeAckInFlight)
	settled := make(chan struct{}, 1)
	var fwg sync.WaitGroup
	flush := func(items []AckMessage) {
		if len(items) == 0 {
			return
		}
		cp := make([]AckMessage, len(items))
		copy(cp, items)
		sem <- struct{}{}
		fwg.Add(1)
		go func() {
			defer func() {
				<-sem
				select {
				case settled <- struct{}{}:
				default:
				}
				fwg.Done()
			}()
			settle, done := context.WithTimeout(baseCtx, DefaultTimeout)
			res, err := c.q.AckBatch(settle, cp)
			done()
			if err != nil {
				c.report(err)
			} else if res != nil && len(res.Lost) > 0 {
				for _, id := range res.Lost {
					c.report(NewSdkError(KindHTTP, CodeLeaseLost, "Lease lost for message "+id+".", 409, nil))
				}
			}
		}()
	}
	batch := make([]AckMessage, 0, MaxQueueBatchMessages)
	open := true
	for open || len(batch) > 0 {
		var in <-chan AckMessage
		if open && len(batch) < MaxQueueBatchMessages {
			in = c.acks
		}
		if in != nil {
			select {
			case next, ok := <-in:
				if !ok {
					open = false
				} else {
					batch = append(batch, next)
				}
				continue
			default:
			}
		}
		if len(batch) > 0 && (len(sem) == 0 || (len(batch) >= consumeAckBatch && len(sem) < cap(sem))) {
			flush(batch)
			batch = batch[:0]
			continue
		}
		select {
		case next, ok := <-in:
			if !ok {
				open = false
			} else {
				batch = append(batch, next)
			}
		case <-settled:
		}
	}
	fwg.Wait()
}

func (c *consumer) invoke(ctx context.Context, delivery *QueueDelivery) (err error) {
	defer func() {
		if v := recover(); v != nil {
			err = callbackPanicked("queue handler", v)
		}
	}()
	return c.handler(ctx, delivery)
}

func (c *consumer) report(err error) {
	if c.onError == nil || err == nil {
		return
	}
	func() {
		defer func() { _ = recover() }()
		c.onError(err)
	}()
}

func truncateNativeQueueError(s string) string {
	if len(s) <= MaxNativeQueueErrorLength {
		return s
	}
	end := MaxNativeQueueErrorLength
	for end > 0 && !utf8.RuneStart(s[end]) {
		end--
	}
	return strings.Clone(s[:end])
}

func isConsumeReceiveRetryable(err error) bool {
	if IsRetryable(err) {
		return true
	}
	sdkErr, ok := AsSdkError(err)
	if !ok || neverRetryable(sdkErr.Code) {
		return false
	}
	return sdkErr.Kind == KindNetwork || sdkErr.Kind == KindTimeout || (sdkErr.Kind == KindHTTP && retryableStatus(sdkErr.Status))
}

func consumeBackoff(failures int, err error) time.Duration {
	if sdkErr, ok := AsSdkError(err); ok && sdkErr.HasRetryAfter && sdkErr.RetryAfterSeconds > 0 {
		return time.Duration(min(sdkErr.RetryAfterSeconds, 60)) * time.Second
	}
	delay := 100 * time.Millisecond << min(failures, 6)
	return min(delay, 5*time.Second)
}

func sleepContext(ctx context.Context, d time.Duration) bool {
	timer := time.NewTimer(d)
	defer timer.Stop()
	select {
	case <-ctx.Done():
		return false
	case <-timer.C:
		return true
	}
}
