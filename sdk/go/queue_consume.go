package terrascale

import (
	"context"
	"sync"
	"time"
)

const (
	DefaultConsumeBatch = 10
	DefaultConsumeWait  = 20 * time.Second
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

type consumer struct {
	q       *NativeQueue
	handler QueueHandler
	batch   int
	slots   chan struct{}
	wait    time.Duration
	vis     time.Duration
	retry   func(*QueueDelivery, error) time.Duration
	onError func(error)
	renew   bool
	wg      sync.WaitGroup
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
	c.slots = make(chan struct{}, concurrency)
	defer c.wg.Wait()
	return c.run(ctx)
}

func (c *consumer) run(ctx context.Context) error {
	failures := 0
	for {
		select {
		case <-ctx.Done():
			return nil
		case c.slots <- struct{}{}:
		}
		free := 1
		for free < c.batch {
			select {
			case c.slots <- struct{}{}:
				free++
				continue
			default:
			}
			break
		}
		limit := free
		deliveries, err := c.q.Receive(ctx, &ReceiveOptions{Limit: &limit, Wait: c.wait, Visibility: c.vis})
		for i := len(deliveries); i < free; i++ {
			<-c.slots
		}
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
		for i := range deliveries {
			delivery := deliveries[i]
			c.wg.Add(1)
			go c.process(ctx, &delivery)
		}
	}
}

func (c *consumer) process(ctx context.Context, delivery *QueueDelivery) {
	defer c.wg.Done()
	defer func() { <-c.slots }()
	hctx, cancel := context.WithCancel(ctx)
	defer cancel()
	lost := make(chan struct{})
	stopRenew := c.startRenewal(hctx, delivery, cancel, lost)
	err := c.invoke(hctx, delivery)
	stopRenew()
	select {
	case <-lost:
		return
	default:
	}
	settle, done := context.WithTimeout(context.WithoutCancel(ctx), DefaultTimeout)
	defer done()
	if err == nil {
		if _, ackErr := c.q.Ack(settle, delivery.ID, delivery.Lease); ackErr != nil {
			c.report(ackErr)
		}
		return
	}
	c.report(err)
	var delay time.Duration
	if c.retry != nil {
		delay = max(c.retry(delivery, err), 0)
	}
	if _, retryErr := c.q.Retry(settle, delivery.ID, delivery.Lease, delay); retryErr != nil {
		c.report(retryErr)
	}
}

func (c *consumer) invoke(ctx context.Context, delivery *QueueDelivery) (err error) {
	defer func() {
		if v := recover(); v != nil {
			err = callbackPanicked("queue handler", v)
		}
	}()
	return c.handler(ctx, delivery)
}

func (c *consumer) startRenewal(ctx context.Context, delivery *QueueDelivery, cancel context.CancelFunc, lost chan struct{}) func() {
	if !c.renew {
		return func() {}
	}
	vis := c.vis
	if vis == 0 {
		vis = DefaultQueueVisibility
	}
	stop := make(chan struct{})
	finished := make(chan struct{})
	go func() {
		defer close(finished)
		ticker := time.NewTicker(vis / 2)
		defer ticker.Stop()
		for {
			select {
			case <-stop:
				return
			case <-ctx.Done():
				return
			case <-ticker.C:
				_, err := c.q.Extend(ctx, delivery.ID, delivery.Lease, vis)
				if err == nil {
					continue
				}
				if ErrorCode(err) == CodeLeaseLost {
					close(lost)
					cancel()
					c.report(err)
					return
				}
				if ctx.Err() == nil {
					c.report(err)
				}
			}
		}
	}()
	return func() {
		close(stop)
		<-finished
	}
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
