package terrascale

import (
	"context"
	"encoding/json"
	"net/http"
	"strconv"
	"time"
)

const (
	CodeLeaseLost          = "lease_lost"
	MaxQueueBatchMessages  = 250
	MaxQueueReceiveLimit   = 100
	MaxQueueBodyBytes      = 256 * 1024
	MaxQueueWait           = 30 * time.Second
	MaxQueueVisibility     = time.Hour
	MaxQueueAttempts       = 100
	MaxResourceNameLength  = 96
	DefaultQueueVisibility = 30 * time.Second
)

type QueueStats struct {
	Name              string `json:"name"`
	Ready             int64  `json:"ready"`
	Delayed           int64  `json:"delayed"`
	InFlight          int64  `json:"inFlight"`
	Dead              int64  `json:"dead"`
	OldestAt          string `json:"oldestAt,omitempty"`
	MaxAttempts       int    `json:"maxAttempts"`
	VisibilitySeconds int    `json:"visibilitySeconds"`
	Enqueued          int64  `json:"enqueued"`
	Acknowledged      int64  `json:"acknowledged"`
}

type QueueConfig struct {
	MaxAttempts *int
	Visibility  time.Duration
}

type SendOptions struct {
	Delay           time.Duration
	DeliverAt       *time.Time
	DeduplicationID string
	Group           string
}

type QueueMessage struct {
	Body any
	SendOptions
}

type SentMessage struct {
	ID        string `json:"id"`
	Duplicate bool   `json:"duplicate"`
}

type ReceiveOptions struct {
	Limit      *int
	Wait       time.Duration
	Visibility time.Duration
}

type QueueDelivery struct {
	ID         string          `json:"id"`
	Body       json.RawMessage `json:"body"`
	Group      string          `json:"group,omitempty"`
	Attempt    int             `json:"attempt"`
	EnqueuedAt string          `json:"enqueuedAt"`
	Lease      string          `json:"lease"`
	ExpiresAt  string          `json:"expiresAt"`
}

func (d *QueueDelivery) Decode(out any) error {
	if err := unmarshalExact(d.Body, out); err != nil {
		return parseError("Failed to decode queue message body: "+err.Error(), 0, err)
	}
	return nil
}

type DeadMessage struct {
	ID         string          `json:"id"`
	Body       json.RawMessage `json:"body"`
	Group      string          `json:"group,omitempty"`
	Attempt    int             `json:"attempt"`
	EnqueuedAt string          `json:"enqueuedAt"`
}

func (d *DeadMessage) Decode(out any) error {
	if err := unmarshalExact(d.Body, out); err != nil {
		return parseError("Failed to decode queue message body: "+err.Error(), 0, err)
	}
	return nil
}

type LeaseResult struct {
	ID        string `json:"id"`
	ExpiresAt string `json:"expiresAt,omitempty"`
}

type ReplayResult struct {
	ID string `json:"id"`
}

type NativeQueue struct {
	db   *Database
	name string
	err  error
}

type queueSendWire struct {
	Body            json.RawMessage `json:"body"`
	DelayMs         *int64          `json:"delayMs,omitempty"`
	DeliverAt       string          `json:"deliverAt,omitempty"`
	DeduplicationID string          `json:"deduplicationId,omitempty"`
	Group           string          `json:"group,omitempty"`
}

type queueConfigWire struct {
	MaxAttempts       *int `json:"maxAttempts,omitempty"`
	VisibilitySeconds *int `json:"visibilitySeconds,omitempty"`
}

type queueReceiveWire struct {
	Limit             *int   `json:"limit,omitempty"`
	WaitMs            *int64 `json:"waitMs,omitempty"`
	VisibilitySeconds *int   `json:"visibilitySeconds,omitempty"`
}

type queueLeaseWire struct {
	ID                string `json:"id"`
	Lease             string `json:"lease"`
	DelayMs           *int64 `json:"delayMs,omitempty"`
	VisibilitySeconds *int   `json:"visibilitySeconds,omitempty"`
}

func checkResourceName(kind, name string) error {
	if name == "" || len(name) > MaxResourceNameLength {
		return validationError(kind + " names must be 1 to " + strconv.Itoa(MaxResourceNameLength) + " characters.")
	}
	for i := 0; i < len(name); i++ {
		c := name[i]
		switch {
		case 'a' <= c && c <= 'z', 'A' <= c && c <= 'Z', '0' <= c && c <= '9', c == '_', c == ':', c == '-':
		default:
			return validationError(kind + " name " + strconv.Quote(name) + " may only contain letters, digits, '_', ':' and '-'.")
		}
	}
	return nil
}

func (db *Database) Queue(name string) *NativeQueue {
	return &NativeQueue{db: db, name: name, err: checkResourceName("Queue", name)}
}

func (db *Database) ListQueues(ctx context.Context) ([]QueueStats, error) {
	path, err := db.path("queues")
	if err != nil {
		return nil, err
	}
	items, _, err := fetchArrayField[QueueStats](ctx, db.t, &call{method: http.MethodGet, path: path}, "queues", "a")
	return items, err
}

func (q *NativeQueue) Name() string {
	return q.name
}

func (q *NativeQueue) path(action string) (string, error) {
	if q.err != nil {
		return "", q.err
	}
	return q.db.path("queues", q.name, action)
}

func (q *NativeQueue) Configure(ctx context.Context, cfg QueueConfig) (*QueueStats, error) {
	path, err := q.path("configure")
	if err != nil {
		return nil, err
	}
	body := queueConfigWire{MaxAttempts: cfg.MaxAttempts}
	if cfg.MaxAttempts != nil && (*cfg.MaxAttempts < 1 || *cfg.MaxAttempts > MaxQueueAttempts) {
		return nil, validationError("maxAttempts must be between 1 and " + strconv.Itoa(MaxQueueAttempts) + ".")
	}
	if cfg.Visibility != 0 {
		seconds, err := visibilitySeconds(cfg.Visibility)
		if err != nil {
			return nil, err
		}
		body.VisibilitySeconds = &seconds
	}
	return fetchJSON[QueueStats](ctx, q.db.t, &call{method: http.MethodPost, path: path, json: &body})
}

func (q *NativeQueue) Send(ctx context.Context, body any, opts *SendOptions) (*SentMessage, error) {
	path, err := q.path("send")
	if err != nil {
		return nil, err
	}
	msg := QueueMessage{Body: body}
	if opts != nil {
		msg.SendOptions = *opts
	}
	wire, err := encodeQueueMessage(msg)
	if err != nil {
		return nil, err
	}
	return fetchJSON[SentMessage](ctx, q.db.t, &call{method: http.MethodPost, path: path, json: wire})
}

func (q *NativeQueue) SendBatch(ctx context.Context, messages []QueueMessage) ([]SentMessage, error) {
	path, err := q.path("batch")
	if err != nil {
		return nil, err
	}
	if len(messages) == 0 || len(messages) > MaxQueueBatchMessages {
		return nil, validationError("A queue batch must contain 1 to " + strconv.Itoa(MaxQueueBatchMessages) + " messages.")
	}
	wires := make([]*queueSendWire, len(messages))
	for i, msg := range messages {
		wire, err := encodeQueueMessage(msg)
		if err != nil {
			return nil, err
		}
		wires[i] = wire
	}
	body := struct {
		Messages []*queueSendWire `json:"messages"`
	}{Messages: wires}
	items, _, err := fetchArrayField[SentMessage](ctx, q.db.t, &call{method: http.MethodPost, path: path, json: &body}, "messages", "a")
	return items, err
}

func (q *NativeQueue) Receive(ctx context.Context, opts *ReceiveOptions) ([]QueueDelivery, error) {
	path, err := q.path("receive")
	if err != nil {
		return nil, err
	}
	var body queueReceiveWire
	var grace time.Duration
	if opts != nil {
		if opts.Limit != nil {
			if *opts.Limit < 1 || *opts.Limit > MaxQueueReceiveLimit {
				return nil, validationError("limit must be between 1 and " + strconv.Itoa(MaxQueueReceiveLimit) + ".")
			}
			body.Limit = opts.Limit
		}
		if opts.Wait < 0 || opts.Wait > MaxQueueWait {
			return nil, validationError("wait must be between 0 and 30s.")
		}
		if opts.Wait > 0 {
			ms := opts.Wait.Milliseconds()
			body.WaitMs = &ms
			grace = opts.Wait
		}
		if opts.Visibility != 0 {
			seconds, err := visibilitySeconds(opts.Visibility)
			if err != nil {
				return nil, err
			}
			body.VisibilitySeconds = &seconds
		}
	}
	items, _, err := fetchArrayField[QueueDelivery](ctx, q.db.t, &call{method: http.MethodPost, path: path, json: &body, grace: grace}, "messages", "a")
	return items, err
}

func (q *NativeQueue) Ack(ctx context.Context, id, lease string) (*LeaseResult, error) {
	return q.lease(ctx, "ack", queueLeaseWire{ID: id, Lease: lease})
}

func (q *NativeQueue) Retry(ctx context.Context, id, lease string, delay time.Duration) (*LeaseResult, error) {
	wire := queueLeaseWire{ID: id, Lease: lease}
	if delay < 0 {
		return nil, validationError("Retry delay must not be negative.")
	}
	if delay > 0 {
		ms := ceilMillis(delay)
		wire.DelayMs = &ms
	}
	return q.lease(ctx, "retry", wire)
}

func (q *NativeQueue) Extend(ctx context.Context, id, lease string, visibility time.Duration) (*LeaseResult, error) {
	wire := queueLeaseWire{ID: id, Lease: lease}
	if visibility != 0 {
		seconds, err := visibilitySeconds(visibility)
		if err != nil {
			return nil, err
		}
		wire.VisibilitySeconds = &seconds
	}
	return q.lease(ctx, "extend", wire)
}

func (q *NativeQueue) Dead(ctx context.Context) ([]DeadMessage, error) {
	path, err := q.path("dead")
	if err != nil {
		return nil, err
	}
	items, _, err := fetchArrayField[DeadMessage](ctx, q.db.t, &call{method: http.MethodGet, path: path}, "messages", "a")
	return items, err
}

func (q *NativeQueue) Replay(ctx context.Context, id string) (*ReplayResult, error) {
	path, err := q.path("replay")
	if err != nil {
		return nil, err
	}
	if id == "" {
		return nil, validationError("Message id is required.")
	}
	body := struct {
		ID string `json:"id"`
	}{ID: id}
	return fetchJSON[ReplayResult](ctx, q.db.t, &call{method: http.MethodPost, path: path, json: &body})
}

func (q *NativeQueue) lease(ctx context.Context, action string, wire queueLeaseWire) (*LeaseResult, error) {
	path, err := q.path(action)
	if err != nil {
		return nil, err
	}
	if wire.ID == "" || wire.Lease == "" {
		return nil, validationError("Message id and lease are required.")
	}
	return fetchJSON[LeaseResult](ctx, q.db.t, &call{method: http.MethodPost, path: path, json: &wire})
}

func visibilitySeconds(d time.Duration) (int, error) {
	if d < time.Second || d > MaxQueueVisibility {
		return 0, validationError("Visibility must be between 1s and 1h.")
	}
	return int((d + time.Second - 1) / time.Second), nil
}

func ceilMillis(d time.Duration) int64 {
	return int64((d + time.Millisecond - 1) / time.Millisecond)
}

func encodeQueueMessage(msg QueueMessage) (*queueSendWire, error) {
	raw, err := marshalJSON(msg.Body)
	if err != nil {
		return nil, invalidDocumentError("Queue message body could not be encoded as JSON: " + err.Error())
	}
	if len(raw) > MaxQueueBodyBytes {
		return nil, validationError("Queue message bodies must be at most 256 KiB.")
	}
	wire := &queueSendWire{Body: raw, DeduplicationID: msg.DeduplicationID, Group: msg.Group}
	if msg.Delay < 0 {
		return nil, validationError("Queue message delay must not be negative.")
	}
	if msg.Delay > 0 && msg.DeliverAt != nil {
		return nil, validationError("Set either a delay or deliverAt, not both.")
	}
	if msg.Delay > 0 {
		ms := ceilMillis(msg.Delay)
		wire.DelayMs = &ms
	}
	if msg.DeliverAt != nil {
		wire.DeliverAt = FormatTime(*msg.DeliverAt)
	}
	return wire, nil
}
