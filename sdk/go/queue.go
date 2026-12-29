package terrascale

import (
	"context"
	"encoding/json"
	"net/http"
	"os"
	"strconv"
	"time"
)

type QueueOptions struct {
	Collection        string
	Tenant            string
	VisibilityTimeout time.Duration
	MaxAttempts       int
	RetryBaseDelay    *time.Duration
	RetryMaxDelay     time.Duration
	ScanLimit         int
	KeepCompletedKeys *bool
	ConsumerID        string
	Now               func() time.Time
}

type EnqueueOptions struct {
	IdempotencyKey string
	Delay          time.Duration
	MaxAttempts    int
}

type QueueEnqueued struct {
	ID        string
	Key       string
	VisibleAt time.Time
	Duplicate bool
	State     QueueMessageState
	Attempts  int
}

type QueueStoreReady struct {
	Collection string
	Created    bool
}

type QueueClient struct {
	db    *Database
	opts  QueueOptions
	store *Collection[queueFields]
	docs  *Collection[Document]
}

type Queue[T any] struct {
	client *QueueClient
	name   string
	decode func(json.RawMessage) (T, error)
}

const (
	DefaultQueueMaxAttempts  = 5
	DefaultVisibilityTimeout = 30 * time.Second
	MinVisibilityTimeout     = time.Second
	DefaultRetryBaseDelay    = time.Second
	DefaultRetryMaxDelay     = 5 * time.Minute
	DefaultQueueScanLimit    = 16
	MaxQueueScanLimit        = 100
	MaxQueueLeaseMessages    = 100
	maxQueueScanRounds       = 4
	maxQueueEnqueueRetries   = 3
)

func defaultConsumerID() string {
	host, err := os.Hostname()
	if err != nil || host == "" {
		host = "go"
	}
	return host + "-" + strconv.Itoa(os.Getpid())
}

func (db *Database) Queues(opts *QueueOptions) (*QueueClient, error) {
	var o QueueOptions
	if opts != nil {
		o = *opts
	}
	if o.Collection == "" {
		o.Collection = DefaultQueueCollection
	}
	if o.VisibilityTimeout == 0 {
		o.VisibilityTimeout = DefaultVisibilityTimeout
	}
	if o.MaxAttempts == 0 {
		o.MaxAttempts = DefaultQueueMaxAttempts
	}
	if o.RetryBaseDelay == nil {
		o.RetryBaseDelay = Ptr(DefaultRetryBaseDelay)
	} else {
		o.RetryBaseDelay = Ptr(*o.RetryBaseDelay)
	}
	if o.RetryMaxDelay == 0 {
		o.RetryMaxDelay = DefaultRetryMaxDelay
	}
	if o.ScanLimit == 0 {
		o.ScanLimit = DefaultQueueScanLimit
	}
	if o.KeepCompletedKeys == nil {
		o.KeepCompletedKeys = Bool(true)
	} else {
		o.KeepCompletedKeys = Bool(*o.KeepCompletedKeys)
	}
	if o.ConsumerID == "" {
		o.ConsumerID = defaultConsumerID()
	}
	if o.Now == nil {
		o.Now = time.Now
	}
	if err := validateQueueOptions(o); err != nil {
		return nil, err
	}
	return &QueueClient{db: db, opts: o, store: CollectionOf[queueFields](db, o.Collection), docs: db.Collection(o.Collection)}, nil
}

func queueInvalidOptions(message string) *SdkError {
	return NewSdkError(KindInvalid, "queue_invalid_options", message, 0, nil)
}

func validateQueueOptions(o QueueOptions) error {
	switch {
	case !isValidQueueCollection(o.Collection):
		return queueInvalidOptions("Collection must match ^[a-z][a-z0-9_]{0,62}$.")
	case !IsValidQueueTenant(o.Tenant):
		return queueInvalidOptions("Tenant must be at most 128 characters of letters, digits, '_', '-', '.' or ':'.")
	case o.MaxAttempts < 1:
		return queueInvalidOptions("MaxAttempts must be at least 1.")
	case o.ScanLimit < 1 || o.ScanLimit > MaxQueueScanLimit:
		return queueInvalidOptions("ScanLimit must be between 1 and 100.")
	case o.VisibilityTimeout < MinVisibilityTimeout:
		return queueInvalidOptions("VisibilityTimeout must be at least one second.")
	case *o.RetryBaseDelay < 0:
		return queueInvalidOptions("RetryBaseDelay must be zero or more.")
	case o.RetryMaxDelay < *o.RetryBaseDelay:
		return queueInvalidOptions("RetryMaxDelay must be at least RetryBaseDelay.")
	}
	return nil
}

func (q *QueueClient) Database() *Database {
	return q.db
}

func (q *QueueClient) Options() QueueOptions {
	o := q.opts
	o.RetryBaseDelay = Ptr(*q.opts.RetryBaseDelay)
	o.KeepCompletedKeys = Bool(*q.opts.KeepCompletedKeys)
	return o
}

func (q *QueueClient) Tenant() string {
	return q.opts.Tenant
}

func (q *QueueClient) Store() *Collection[Document] {
	return q.docs
}

func (q *QueueClient) ForTenant(tenant string) (*QueueClient, error) {
	o := q.Options()
	o.Tenant = tenant
	return q.db.Queues(&o)
}

func QueueOf[T any](client *QueueClient, name string) (*Queue[T], error) {
	if !IsValidQueueName(name) {
		return nil, queueInvalidOptions("Queue name must be 1 to 128 characters of letters, digits, '_', '-', '.' or ':'.")
	}
	return &Queue[T]{client: client, name: name}, nil
}

func QueueOfWithDecoder[T any](client *QueueClient, name string, decode func(json.RawMessage) (T, error)) (*Queue[T], error) {
	if !IsValidQueueName(name) {
		return nil, queueInvalidOptions("Queue name must be 1 to 128 characters of letters, digits, '_', '-', '.' or ':'.")
	}
	if decode == nil {
		return nil, queueInvalidOptions("decode function must not be nil.")
	}
	return &Queue[T]{client: client, name: name, decode: decode}, nil
}

func isQueueExists(err error) bool {
	sdkErr, ok := AsSdkError(err)
	if !ok {
		return false
	}
	return sdkErr.Status == http.StatusConflict || sdkErr.Code == CodeCollectionExists
}

func (q *QueueClient) Ensure(ctx context.Context) (*QueueStoreReady, error) {
	store := q.docs
	created, err := store.Create(ctx)
	if err != nil && !isQueueExists(err) {
		return nil, err
	}
	def := created
	if def == nil {
		if def, err = store.Describe(ctx); err != nil {
			return nil, err
		}
	}
	ready := &QueueStoreReady{Collection: q.opts.Collection, Created: created != nil}
	for _, idx := range def.Indexes {
		if idx.Name == QueueScanIndex {
			return ready, nil
		}
	}
	if _, err := store.CreateIndex(ctx, QueueScanIndex, QueueScanIndexFields(), false); err != nil && !isQueueDuplicate(err) {
		return nil, err
	}
	return ready, nil
}

func (q *Queue[T]) Name() string {
	return q.name
}

func (q *Queue[T]) Tenant() string {
	return q.client.opts.Tenant
}

func (q *Queue[T]) CollectionName() string {
	return q.client.opts.Collection
}

func (q *Queue[T]) Client() *QueueClient {
	return q.client
}

func (q *Queue[T]) nowMs() int64 {
	return q.client.opts.Now().UnixMilli()
}

func (q *Queue[T]) Enqueue(ctx context.Context, payload T, opts *EnqueueOptions) (*QueueEnqueued, error) {
	var o EnqueueOptions
	if opts != nil {
		o = *opts
	}
	hasKey := o.IdempotencyKey != ""
	if hasKey && !IsValidQueueKey(o.IdempotencyKey) {
		return nil, validationError("Idempotency key must be 1 to 512 characters without newlines.")
	}
	if o.Delay < 0 {
		return nil, validationError("Delay must be zero or more.")
	}
	maxAttempts := o.MaxAttempts
	if maxAttempts == 0 {
		maxAttempts = q.client.opts.MaxAttempts
	}
	if maxAttempts < 1 {
		return nil, validationError("MaxAttempts must be at least 1.")
	}
	encoded, err := marshalJSON(payload)
	if err != nil {
		return nil, invalidDocumentError("Queue payload could not be encoded as JSON: " + err.Error())
	}
	id := ""
	if hasKey {
		id = QueueDocumentID(q.Tenant(), q.name, o.IdempotencyKey)
	}
	var lastErr error
	for range maxQueueEnqueueRetries {
		now := q.nowMs()
		visibleAt := now + queueDelayMillis(o.Delay)
		record := newQueueRecord(id, q.Tenant(), q.name, o.IdempotencyKey, hasKey, json.RawMessage(encoded), maxAttempts, now, visibleAt)
		doc, err := q.client.docs.Insert(ctx, record)
		if err == nil {
			return &QueueEnqueued{ID: doc.ID, Key: o.IdempotencyKey, VisibleAt: time.UnixMilli(visibleAt).UTC(), State: QueueReady}, nil
		}
		if !hasKey || !isQueueDuplicate(err) {
			return nil, err
		}
		dup, err := q.readDuplicate(ctx, id, o.IdempotencyKey)
		if err == nil {
			return dup, nil
		}
		if ErrorCode(err) != CodeDocumentNotFound {
			return nil, err
		}
		lastErr = err
	}
	return nil, lastErr
}

func (q *Queue[T]) readDuplicate(ctx context.Context, id, key string) (*QueueEnqueued, error) {
	doc, err := q.client.store.Get(withNoStoreCache(ctx), id, nil)
	if err != nil {
		return nil, err
	}
	r, ok := readQueueRecord(*doc)
	if !ok || !q.inScope(r) || !r.hasKey || r.key != key {
		return nil, NewSdkError(KindHTTP, CodeConflict, "Document '"+id+"' exists but is not a message of queue '"+q.name+"' for this key.", http.StatusConflict, nil)
	}
	return &QueueEnqueued{ID: id, Key: key, VisibleAt: time.UnixMilli(r.visibleAtMs).UTC(), Duplicate: true, State: parseQueueState(r.state), Attempts: r.attempts}, nil
}

func (q *Queue[T]) Count(ctx context.Context, state QueueMessageState) (int64, error) {
	if _, err := queueStateName(state); err != nil {
		return 0, err
	}
	return q.client.store.Count(ctx, Ptr(And(q.scopeFilter(), Eq(queueFieldState, string(state)))))
}

func (q *Queue[T]) scopeFilter() FilterNode {
	return And(Eq(queueFieldTenant, q.Tenant()), Eq(queueFieldQueue, q.name))
}

func (q *Queue[T]) inScope(r queueRecord) bool {
	return r.tenant == q.Tenant() && r.queue == q.name
}

func queueStateName(state QueueMessageState) (string, error) {
	switch state {
	case QueueReady, QueueLeased, QueueDone, QueueDead:
		return string(state), nil
	}
	return "", validationError("Unknown queue message state '" + string(state) + "'.")
}

func parseQueueState(state string) QueueMessageState {
	switch QueueMessageState(state) {
	case QueueLeased, QueueDone, QueueDead:
		return QueueMessageState(state)
	}
	return QueueReady
}

func isQueueDuplicate(err error) bool {
	sdkErr, ok := AsSdkError(err)
	if !ok {
		return false
	}
	return sdkErr.Status == http.StatusConflict || sdkErr.Code == CodeUniqueViolation || sdkErr.Code == CodeConflict
}

func IsQueueStale(err error) bool {
	sdkErr, ok := AsSdkError(err)
	if !ok {
		return false
	}
	return sdkErr.Status == http.StatusNotFound || sdkErr.Status == http.StatusPreconditionFailed ||
		sdkErr.Code == CodePreconditionFailed || sdkErr.Code == CodeDocumentNotFound
}

func queueDelayMillis(d time.Duration) int64 {
	ms := d.Milliseconds()
	if d%time.Millisecond > 0 {
		ms++
	}
	return ms
}
