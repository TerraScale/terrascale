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
	DefaultConsumeBatch = 10
	DefaultConsumeWait  = 20 * time.Second
	ackCoalesceDelay    = time.Millisecond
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
	q        *NativeQueue
	vis      time.Duration
	interval time.Duration
	onError  func(error)
	mu       sync.Mutex
	entries  map[string]*trackedLease
	wake     chan struct{}
	stop     chan struct{}
	wg       sync.WaitGroup
}

func newLeaseTracker(q *NativeQueue, vis time.Duration, onError func(error)) *leaseTracker {
	if vis == 0 {
		vis = DefaultQueueVisibility
	}
	return &leaseTracker{
		q:        q,
		vis:      vis,
		interval: vis / 2,
		onError:  onError,
		entries:  make(map[string]*trackedLease),
		wake:     make(chan struct{}, 1),
		stop:     make(chan struct{}),
	}
}

func (lt *leaseTracker) start(ctx context.Context) {
	lt.wg.Add(1)
	go lt.run(context.WithoutCancel(ctx))
}

func (lt *leaseTracker) close() {
	close(lt.stop)
	lt.wg.Wait()
}

func (lt *leaseTracker) track(id, lease string) *trackedLease {
	now := time.Now()
	e := &trackedLease{
		id:      id,
		lease:   lease,
		renewAt: now.Add(lt.interval),
	}
	lt.mu.Lock()
	wasEmpty := len(lt.entries) == 0
	lt.entries[id] = e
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
	if cur, ok := lt.entries[e.id]; ok && cur == e {
		delete(lt.entries, e.id)
	}
	lost := e.lost.Load()
	lt.mu.Unlock()
	return lost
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
		for _, e := range lt.entries {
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

		for _, e := range due {
			select {
			case <-lt.stop:
				return
			default:
			}
			extCtx, done := context.WithTimeout(baseCtx, DefaultTimeout)
			_, err := lt.q.Extend(extCtx, e.id, e.lease, lt.vis)
			done()
			if err == nil {
				lt.mu.Lock()
				if !e.done {
					e.renewAt = time.Now().Add(lt.interval)
				}
				lt.mu.Unlock()
				continue
			}
			if ErrorCode(err) == CodeLeaseLost {
				var cancel func()
				lt.mu.Lock()
				e.lost.Store(true)
				cancel = e.cancel
				if cur, ok := lt.entries[e.id]; ok && cur == e {
					delete(lt.entries, e.id)
				}
				lt.mu.Unlock()
				if cancel != nil {
					cancel()
				}
				if lt.onError != nil {
					lt.onError(err)
				}
				continue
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

		if len(due) > 0 {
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
	q           *NativeQueue
	handler     QueueHandler
	batch       int
	concurrency int
	wait        time.Duration
	vis         time.Duration
	retry       func(*QueueDelivery, error) time.Duration
	onError     func(error)
	renew       bool
	tracker     *leaseTracker
	pending     atomic.Int64
	wakeRecv    chan struct{}
	jobs        chan queuedDelivery
	acks        chan AckMessage
	ackWG       sync.WaitGroup
	workerWG    sync.WaitGroup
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
	if opts != nil {
		if opts.Batch < 0 || opts.Batch > MaxQueueReceiveLimit {
			return validationError("Batch must be between 1 and 100.")
		}
		if opts.Batch > 0 {
			c.batch = opts.Batch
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
	bufCap := max(concurrency+c.batch, c.batch*2)
	c.wakeRecv = make(chan struct{}, 1)
	c.jobs = make(chan queuedDelivery, bufCap)
	c.acks = make(chan AckMessage, max(bufCap*2, MaxQueueBatchMessages))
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
	recvErr := c.runReceiver(ctx, bufCap)
	close(c.jobs)
	c.workerWG.Wait()
	close(c.acks)
	c.ackWG.Wait()
	return recvErr
}

func (c *consumer) runReceiver(ctx context.Context, maxBuffered int) error {
	failures := 0
	limit := c.batch
	for {
		if ctx.Err() != nil {
			return nil
		}
		free := maxBuffered - int(c.pending.Load())
		if free <= 0 {
			select {
			case <-ctx.Done():
				return nil
			case <-c.wakeRecv:
			}
			continue
		}
		reqLimit := min(limit, free)
		deliveries, err := c.q.Receive(ctx, &ReceiveOptions{Limit: &reqLimit, Wait: c.wait, Visibility: c.vis})
		if err != nil {
			if ctx.Err() != nil {
				return nil
			}
			if !IsRetryable(err) {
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
		if len(deliveries) == 0 {
			continue
		}
		c.pending.Add(int64(len(deliveries)))
		for i := range deliveries {
			d := deliveries[i]
			var entry *trackedLease
			if c.tracker != nil {
				entry = c.tracker.track(d.ID, d.Lease)
			}
			item := queuedDelivery{delivery: d, lease: entry}
			select {
			case c.jobs <- item:
			case <-ctx.Done():
				c.doneOne()
				if c.tracker != nil {
					c.tracker.untrack(entry)
				}
				for j := i + 1; j < len(deliveries); j++ {
					c.doneOne()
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
	select {
	case c.wakeRecv <- struct{}{}:
	default:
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
	err := c.invoke(hctx, delivery)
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
	batch := make([]AckMessage, 0, MaxQueueBatchMessages)
	timer := time.NewTimer(ackCoalesceDelay)
	timer.Stop()
	defer timer.Stop()
	flush := func() {
		if len(batch) == 0 {
			return
		}
		settle, done := context.WithTimeout(baseCtx, DefaultTimeout)
		res, err := c.q.AckBatch(settle, batch)
		done()
		if err != nil {
			c.report(err)
		} else if res != nil && len(res.Lost) > 0 {
			for _, id := range res.Lost {
				c.report(NewSdkError(KindHTTP, CodeLeaseLost, "Lease lost for message "+id+".", 409, nil))
			}
		}
		batch = batch[:0]
	}
	for first := range c.acks {
		batch = append(batch, first)
		closed := false
		for len(batch) < MaxQueueBatchMessages {
			select {
			case next, ok := <-c.acks:
				if !ok {
					closed = true
					break
				}
				batch = append(batch, next)
			default:
				goto drained
			}
			if closed {
				break
			}
		}
	drained:
		if closed || len(batch) >= MaxQueueBatchMessages || c.concurrency == 1 || c.pending.Load() == 0 {
			flush()
			if closed {
				return
			}
			continue
		}
		if !timer.Stop() {
			select {
			case <-timer.C:
			default:
			}
		}
		timer.Reset(ackCoalesceDelay)
		waiting := true
		for waiting && len(batch) < MaxQueueBatchMessages {
			select {
			case next, ok := <-c.acks:
				if !ok {
					closed = true
					waiting = false
					break
				}
				batch = append(batch, next)
				if c.pending.Load() == 0 {
					waiting = false
				}
			case <-timer.C:
				waiting = false
			}
		}
		flush()
		if closed {
			return
		}
	}
	flush()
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
