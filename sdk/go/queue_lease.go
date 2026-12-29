package terrascale

import (
	"context"
	cryptorand "crypto/rand"
	"encoding/hex"
	"encoding/json"
	"math/rand/v2"
	"time"
)

type QueueLease[T any] struct {
	ID          string
	Tenant      string
	Queue       string
	Key         string
	Payload     T
	Attempt     int
	MaxAttempts int
	EnqueuedAt  time.Time
	ExpiresAt   time.Time
	LeaseID     string
	Version     string
	LastError   string
}

var queueLeaseFields = []string{queueFieldLeaseOwner, queueFieldLeaseID}

func (q *Queue[T]) Lease(ctx context.Context, visibilityTimeout time.Duration) (*QueueLease[T], error) {
	leases, err := q.LeaseMany(ctx, 1, visibilityTimeout)
	if err != nil {
		return nil, err
	}
	if len(leases) == 0 {
		return nil, nil
	}
	return &leases[0], nil
}

func (q *Queue[T]) LeaseMany(ctx context.Context, maxMessages int, visibilityTimeout time.Duration) ([]QueueLease[T], error) {
	if maxMessages < 1 || maxMessages > MaxQueueLeaseMessages {
		return nil, queueInvalidOptions("maxMessages must be between 1 and 100.")
	}
	timeout, err := q.timeout(visibilityTimeout)
	if err != nil {
		return nil, err
	}
	leased := make([]QueueLease[T], 0, maxMessages)
	limit := max(q.client.opts.ScanLimit, maxMessages)
	for round := 0; round < maxQueueScanRounds && len(leased) < maxMessages; round++ {
		now := q.nowMs()
		page, err := q.client.store.RunQuery(withNoStoreCache(ctx), q.scanRequest(now, limit))
		if err != nil {
			return partialLeases(leased, err)
		}
		items := page.Items
		if len(items) == 0 {
			break
		}
		start := 0
		if round > 0 {
			start = rand.IntN(len(items))
		}
		for i := 0; i < len(items) && len(leased) < maxMessages; i++ {
			r, ok := readQueueRecord(items[(start+i)%len(items)])
			if !ok || !q.inScope(r) || (r.state != string(QueueReady) && r.state != string(QueueLeased)) || r.visibleAtMs > now {
				continue
			}
			lease, err := q.claim(ctx, r, now, timeout)
			if err != nil {
				return partialLeases(leased, err)
			}
			if lease != nil {
				leased = append(leased, *lease)
			}
		}
		if len(items) < limit {
			break
		}
	}
	return leased, nil
}

func partialLeases[T any](leased []QueueLease[T], err error) ([]QueueLease[T], error) {
	if len(leased) > 0 {
		return leased, nil
	}
	return nil, err
}

func (q *Queue[T]) ExtendLease(ctx context.Context, lease *QueueLease[T], visibilityTimeout time.Duration) (*QueueLease[T], error) {
	if lease == nil || lease.Tenant != q.Tenant() || lease.Queue != q.name || lease.Version == "" {
		return nil, validationError("a versioned lease from this tenant and queue is required.")
	}
	timeout, err := q.timeout(visibilityTimeout)
	if err != nil {
		return nil, err
	}
	expiresAt := q.nowMs() + queueDelayMillis(timeout)
	doc, err := q.client.docs.Update(ctx, lease.ID, Patch{queueFieldVisibleAt: expiresAt}, &UpdateOptions{ExpectedUpdatedAt: lease.Version})
	if err != nil {
		return nil, err
	}
	next := *lease
	next.ExpiresAt = time.UnixMilli(expiresAt).UTC()
	next.Version = doc.UpdatedAt
	return &next, nil
}

func (q *Queue[T]) timeout(visibilityTimeout time.Duration) (time.Duration, error) {
	if visibilityTimeout == 0 {
		return q.client.opts.VisibilityTimeout, nil
	}
	if visibilityTimeout < MinVisibilityTimeout {
		return 0, queueInvalidOptions("visibilityTimeout must be at least one second.")
	}
	return visibilityTimeout, nil
}

func (q *Queue[T]) scanRequest(now int64, limit int) QueryRequest {
	return QueryRequest{
		Where: Ptr(And(
			q.scopeFilter(),
			In(queueFieldState, []any{string(QueueReady), string(QueueLeased)}),
			Lte(queueFieldVisibleAt, now),
		)),
		Sort:         []SortSpec{{Field: queueFieldVisibleAt, Direction: Asc}},
		Limit:        Int(limit),
		IncludeTotal: Bool(false),
	}
}

func (q *Queue[T]) claim(ctx context.Context, r queueRecord, now int64, timeout time.Duration) (*QueueLease[T], error) {
	if r.attempts >= r.maxAttempts {
		_, err := q.deadLetterRecord(ctx, r.id, r.version, QueueReasonMaxAttempts, r.lastError, r.lastError != "")
		return nil, skipStale(err)
	}
	expiresAt := now + queueDelayMillis(timeout)
	leaseID := newQueueLeaseID()
	patch := Patch{
		queueFieldState:      string(QueueLeased),
		queueFieldAttempts:   r.attempts + 1,
		queueFieldVisibleAt:  expiresAt,
		queueFieldLeaseOwner: q.client.opts.ConsumerID,
		queueFieldLeaseID:    leaseID,
	}
	doc, err := q.client.docs.Update(ctx, r.id, patch, &UpdateOptions{ExpectedUpdatedAt: r.version})
	if err != nil {
		return nil, skipStale(err)
	}
	var payload T
	raw := r.payload
	if len(raw) == 0 {
		raw = json.RawMessage("null")
	}
	var decodeErr error
	if q.decode != nil {
		payload, decodeErr = q.decode(raw)
	} else {
		decodeErr = json.Unmarshal(raw, &payload)
	}
	if decodeErr != nil {
		_, derr := q.deadLetterRecord(ctx, r.id, doc.UpdatedAt, QueueReasonInvalidPayload, decodeErr.Error(), true)
		return nil, skipStale(derr)
	}
	return &QueueLease[T]{
		ID:          r.id,
		Tenant:      r.tenant,
		Queue:       r.queue,
		Key:         r.key,
		Payload:     payload,
		Attempt:     r.attempts + 1,
		MaxAttempts: r.maxAttempts,
		EnqueuedAt:  time.UnixMilli(r.enqueuedAtMs).UTC(),
		ExpiresAt:   time.UnixMilli(expiresAt).UTC(),
		LeaseID:     leaseID,
		Version:     doc.UpdatedAt,
		LastError:   r.lastError,
	}, nil
}

func skipStale(err error) error {
	if err == nil || IsQueueStale(err) {
		return nil
	}
	return err
}

func (q *Queue[T]) deadLetterRecord(ctx context.Context, id, version, reason, lastError string, hasError bool) (*StoredDocument[Document], error) {
	patch := Patch{
		queueFieldState:      string(QueueDead),
		queueFieldDeadReason: reason,
		queueFieldFinishedAt: q.nowMs(),
	}
	if hasError {
		patch[queueFieldLastError] = truncateQueueError(lastError)
	}
	return q.client.docs.Update(ctx, id, patch, &UpdateOptions{ExpectedUpdatedAt: version, Unset: queueLeaseFields})
}

func newQueueLeaseID() string {
	var b [16]byte
	_, _ = cryptorand.Read(b[:])
	return hex.EncodeToString(b[:])
}
