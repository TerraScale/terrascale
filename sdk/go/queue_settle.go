package terrascale

import (
	"context"
	"encoding/json"
	"time"
)

type QueueAcked struct {
	ID       string
	Retained bool
}

type QueueRetried struct {
	ID           string
	Attempt      int
	VisibleAt    time.Time
	DeadLettered bool
	Reason       string
}

type QueueDeadLettered struct {
	ID       string
	Reason   string
	Attempts int
}

type QueueDeadLetter struct {
	Tenant      string
	Queue       string
	ID          string
	Key         string
	Reason      string
	Attempts    int
	MaxAttempts int
	LastError   string
	EnqueuedAt  time.Time
	DeadAt      *time.Time
	Payload     json.RawMessage
	Version     string
}

type QueueDeadLetterPage struct {
	Items      []QueueDeadLetter
	NextCursor string
}

type QueueRequeued struct {
	ID        string
	VisibleAt time.Time
}

var (
	queueCompletedUnset = []string{queueFieldPayload, queueFieldLeaseOwner, queueFieldLeaseID, queueFieldLastError}
	queueRequeueUnset   = []string{queueFieldDeadReason, queueFieldFinishedAt, queueFieldLeaseOwner, queueFieldLeaseID}
)

func (q *Queue[T]) Ack(ctx context.Context, lease *QueueLease[T]) (*QueueAcked, error) {
	if lease == nil || lease.Tenant != q.Tenant() || lease.Queue != q.name || lease.Version == "" {
		return nil, validationError("a versioned lease from this tenant and queue is required.")
	}
	if *q.client.opts.KeepCompletedKeys && lease.Key != "" {
		patch := Patch{queueFieldState: string(QueueDone), queueFieldFinishedAt: q.nowMs()}
		if _, err := q.client.docs.Update(ctx, lease.ID, patch, &UpdateOptions{ExpectedUpdatedAt: lease.Version, Unset: queueCompletedUnset}); err != nil {
			return nil, err
		}
		return &QueueAcked{ID: lease.ID, Retained: true}, nil
	}
	if _, err := q.client.docs.Delete(ctx, lease.ID, &WriteOptions{ExpectedUpdatedAt: lease.Version}); err != nil {
		return nil, err
	}
	return &QueueAcked{ID: lease.ID}, nil
}

func (q *Queue[T]) Retry(ctx context.Context, lease *QueueLease[T], lastError string, delay *time.Duration) (*QueueRetried, error) {
	if lease == nil || lease.Tenant != q.Tenant() || lease.Queue != q.name || lease.Version == "" {
		return nil, validationError("a versioned lease from this tenant and queue is required.")
	}
	if lease.Attempt >= lease.MaxAttempts {
		if _, err := q.deadLetterRecord(ctx, lease.ID, lease.Version, QueueReasonMaxAttempts, lastError, lastError != ""); err != nil {
			return nil, err
		}
		return &QueueRetried{ID: lease.ID, Attempt: lease.Attempt, DeadLettered: true, Reason: QueueReasonMaxAttempts}, nil
	}
	wait := q.backoff(lease.Attempt)
	if delay != nil {
		wait = *delay
	}
	if wait < 0 {
		return nil, validationError("delay must be zero or more.")
	}
	visibleAt := q.nowMs() + queueDelayMillis(wait)
	patch := Patch{queueFieldState: string(QueueReady), queueFieldVisibleAt: visibleAt}
	if lastError != "" {
		patch[queueFieldLastError] = truncateQueueError(lastError)
	}
	if _, err := q.client.docs.Update(ctx, lease.ID, patch, &UpdateOptions{ExpectedUpdatedAt: lease.Version, Unset: queueLeaseFields}); err != nil {
		return nil, err
	}
	return &QueueRetried{ID: lease.ID, Attempt: lease.Attempt, VisibleAt: time.UnixMilli(visibleAt).UTC()}, nil
}

func (q *Queue[T]) DeadLetter(ctx context.Context, lease *QueueLease[T], lastError string) (*QueueDeadLettered, error) {
	if lease == nil || lease.Tenant != q.Tenant() || lease.Queue != q.name || lease.Version == "" {
		return nil, validationError("a versioned lease from this tenant and queue is required.")
	}
	if _, err := q.deadLetterRecord(ctx, lease.ID, lease.Version, QueueReasonRejected, lastError, lastError != ""); err != nil {
		return nil, err
	}
	return &QueueDeadLettered{ID: lease.ID, Reason: QueueReasonRejected, Attempts: lease.Attempt}, nil
}

func (q *Queue[T]) ListDeadLetters(ctx context.Context, limit int, cursor string) (*QueueDeadLetterPage, error) {
	if limit == 0 {
		limit = 50
	}
	if limit < 1 || limit > MaxQueueScanLimit {
		return nil, queueInvalidOptions("limit must be between 1 and 100.")
	}
	page, err := q.client.store.RunQuery(withNoStoreCache(ctx), QueryRequest{
		Where:        Ptr(And(q.scopeFilter(), Eq(queueFieldState, string(QueueDead)))),
		Limit:        Int(limit),
		Cursor:       cursor,
		IncludeTotal: Bool(false),
	})
	if err != nil {
		return nil, err
	}
	out := &QueueDeadLetterPage{Items: make([]QueueDeadLetter, 0, len(page.Items)), NextCursor: page.NextCursor}
	for _, item := range page.Items {
		r, ok := readQueueRecord(item)
		if !ok || !q.inScope(r) || r.state != string(QueueDead) {
			continue
		}
		letter := QueueDeadLetter{
			Tenant:      r.tenant,
			Queue:       r.queue,
			ID:          r.id,
			Key:         r.key,
			Reason:      r.deadReason,
			Attempts:    r.attempts,
			MaxAttempts: r.maxAttempts,
			LastError:   r.lastError,
			EnqueuedAt:  time.UnixMilli(r.enqueuedAtMs).UTC(),
			Payload:     r.payload,
			Version:     r.version,
		}
		if letter.Reason == "" {
			letter.Reason = QueueReasonRejected
		}
		if r.hasFinished {
			letter.DeadAt = Ptr(time.UnixMilli(r.finishedAtMs).UTC())
		}
		out.Items = append(out.Items, letter)
	}
	return out, nil
}

func (q *Queue[T]) Requeue(ctx context.Context, letter *QueueDeadLetter, delay time.Duration) (*QueueRequeued, error) {
	if letter == nil || letter.Tenant != q.Tenant() || letter.Queue != q.name || letter.Version == "" {
		return nil, validationError("a versioned letter from this tenant and queue is required.")
	}
	if delay < 0 {
		return nil, validationError("delay must be zero or more.")
	}
	visibleAt := q.nowMs() + queueDelayMillis(delay)
	patch := Patch{queueFieldState: string(QueueReady), queueFieldAttempts: 0, queueFieldVisibleAt: visibleAt}
	if _, err := q.client.docs.Update(ctx, letter.ID, patch, &UpdateOptions{ExpectedUpdatedAt: letter.Version, Unset: queueRequeueUnset}); err != nil {
		return nil, err
	}
	return &QueueRequeued{ID: letter.ID, VisibleAt: time.UnixMilli(visibleAt).UTC()}, nil
}

func (q *Queue[T]) DeleteDeadLetter(ctx context.Context, letter *QueueDeadLetter) error {
	if letter == nil || letter.Tenant != q.Tenant() || letter.Queue != q.name || letter.Version == "" {
		return validationError("a versioned letter from this tenant and queue is required.")
	}
	_, err := q.client.docs.Delete(ctx, letter.ID, &WriteOptions{ExpectedUpdatedAt: letter.Version})
	return err
}

func (q *Queue[T]) PurgeCompleted(ctx context.Context, olderThan time.Duration) (*BulkWriteResponse, error) {
	if olderThan < 0 {
		return nil, validationError("olderThan must be zero or more.")
	}
	cutoff := q.nowMs() - queueDelayMillis(olderThan)
	return q.client.docs.BulkDelete(ctx, And(q.scopeFilter(), Eq(queueFieldState, string(QueueDone)), Lt(queueFieldFinishedAt, cutoff)))
}

func (q *Queue[T]) backoff(attempt int) time.Duration {
	base := *q.client.opts.RetryBaseDelay
	maxDelay := q.client.opts.RetryMaxDelay
	if base == 0 {
		return 0
	}
	exp := min(max(attempt-1, 0), 30)
	if base > maxDelay>>exp {
		return maxDelay
	}
	return base << exp
}
