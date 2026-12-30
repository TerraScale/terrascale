package terrascale

import (
	"context"
	"errors"
	"net/http"
	"slices"
	"sync"
)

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

func (c *consumer) leave(deliveries []QueueDelivery) {
	c.leftMu.Lock()
	defer c.leftMu.Unlock()
	for i := range deliveries {
		c.left = append(c.left, AckMessage{ID: deliveries[i].ID, Lease: deliveries[i].Lease})
	}
}

func (q *NativeQueue) handBack(ctx context.Context, messages []AckMessage) {
	inParallel(slices.Collect(slices.Chunk(messages, MaxQueueBatchMessages)), 4, func(part []AckMessage) {
		var failure *SdkError
		_, err := q.Release(ctx, part)
		if errors.As(err, &failure) && (failure.Status == http.StatusNotFound || failure.Status == http.StatusMethodNotAllowed) {
			inParallel(part, 16, func(message AckMessage) {
				_, _ = q.Retry(ctx, message.ID, message.Lease, 0, "")
			})
		}
	})
}

func inParallel[T any](items []T, width int, run func(T)) {
	var group sync.WaitGroup
	slots := make(chan struct{}, width)
	for _, item := range items {
		slots <- struct{}{}
		group.Add(1)
		go func() {
			defer func() { <-slots; group.Done() }()
			run(item)
		}()
	}
	group.Wait()
}
