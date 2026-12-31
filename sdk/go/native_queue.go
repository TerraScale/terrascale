package terrascale

import (
	"context"
	"encoding/json"
	"io"
	"net/http"
	"strconv"
	"time"
)

const (
	CodeLeaseLost             = "lease_lost"
	MaxQueueBatchMessages     = 250
	MaxQueueReceiveLimit      = 250
	MaxTopicBatchMessages     = 100
	MaxQueuePriority          = 9
	MaxQueueExpiry            = 14 * 24 * time.Hour
	MaxQueueBodyBytes         = 256 * 1024
	MaxQueueWait              = 30 * time.Second
	MaxQueueVisibility        = time.Hour
	MaxQueueDelay             = 7 * 24 * time.Hour
	MaxQueueAttempts          = 100
	MaxQueueReplayIDs         = 100
	MaxNativeQueueErrorLength = 2000
	MaxResourceNameLength     = 96
	MaxQueueMetadataLength    = 128
	DefaultQueueVisibility    = 30 * time.Second
)

type QueueStats struct {
	Name                 string `json:"name"`
	Ready                int64  `json:"ready"`
	Delayed              int64  `json:"delayed"`
	InFlight             int64  `json:"inFlight"`
	Dead                 int64  `json:"dead"`
	ExpiredLeases        int64  `json:"expiredLeases"`
	OldestReadyAt        string `json:"oldestReadyAt,omitempty"`
	OldestExpiredLeaseAt string `json:"oldestExpiredLeaseAt,omitempty"`
	LastReceivedAt       string `json:"lastReceivedAt,omitempty"`
	MaxAttempts          int    `json:"maxAttempts"`
	VisibilitySeconds    int    `json:"visibilitySeconds"`
	Enqueued             int64  `json:"enqueued"`
	Acknowledged         int64  `json:"acknowledged"`

	Paused               bool                `json:"paused"`
	DeduplicationSeconds int                 `json:"deduplicationSeconds"`
	ContentDeduplication bool                `json:"contentDeduplication"`
	DropExpired          bool                `json:"dropExpired"`
	DeadReasons          map[string]int64    `json:"deadReasons,omitempty"`
	MaxInFlight          *int                `json:"maxInFlight,omitempty"`
	RateLimit            *QueueRateLimit     `json:"rateLimit,omitempty"`
	Topics               []QueueSubscription `json:"topics,omitempty"`
}

type QueueRateLimit struct {
	Messages int `json:"messages"`
	Seconds  int `json:"seconds,omitempty"`
}

type QueueSubscription struct {
	Topic  string          `json:"topic"`
	Filter json.RawMessage `json:"filter,omitempty"`
}

type QueueListOptions struct {
	Limit  *int
	Cursor string
}

type QueueListPage struct {
	Queues     []QueueStats `json:"queues"`
	NextCursor string       `json:"nextCursor,omitempty"`
}

type QueueConfig struct {
	MaxAttempts          *int
	Visibility           time.Duration
	Paused               *bool
	Deduplication        time.Duration
	ContentDeduplication *bool
	DropExpired          *bool
	MaxInFlight          *int
	RateLimit            *QueueRateLimit
}

type SendOptions struct {
	Delay            time.Duration
	DeliverAt        *time.Time
	DeduplicationID  string
	Group            string
	Tenant           string
	ReplaceDuplicate bool
	Priority         int
	ExpiresIn        time.Duration
}

type QueueMessage struct {
	Body any
	SendOptions
}

type SentMessage struct {
	ID        string `json:"id"`
	Duplicate bool   `json:"duplicate"`
	Replaced  string `json:"replaced,omitempty"`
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
	Tenant     string          `json:"tenant,omitempty"`
	Attempt    int             `json:"attempt"`
	EnqueuedAt string          `json:"enqueuedAt"`
	Lease      string          `json:"lease"`
	ExpiresAt  string          `json:"expiresAt"`
}

func (d *QueueDelivery) Decode(out any) error {
	if fastUnmarshalInto(d.Body, out) {
		return nil
	}
	if err := unmarshalExact(d.Body, out); err != nil {
		return parseError("Failed to decode queue message body: "+err.Error(), 0, err)
	}
	return nil
}

type QueueMessageInfo struct {
	ID         string          `json:"id"`
	Body       json.RawMessage `json:"body"`
	State      string          `json:"state"`
	Group      string          `json:"group,omitempty"`
	Tenant     string          `json:"tenant,omitempty"`
	Attempt    int             `json:"attempt"`
	EnqueuedAt string          `json:"enqueuedAt"`
	DueAt      string          `json:"dueAt,omitempty"`
	ExpiresAt  string          `json:"expiresAt,omitempty"`
	LastError  string          `json:"lastError,omitempty"`
	DeadReason string          `json:"deadReason,omitempty"`
}

func (m *QueueMessageInfo) Decode(out any) error {
	if err := unmarshalExact(m.Body, out); err != nil {
		return parseError("Failed to decode queue message body: "+err.Error(), 0, err)
	}
	return nil
}

type BrowseOptions struct {
	State  string
	Limit  *int
	Cursor string
}

type QueueMessagesPage struct {
	Messages   []QueueMessageInfo `json:"messages"`
	NextCursor string             `json:"nextCursor,omitempty"`
}

type LeaseResult struct {
	ID        string `json:"id"`
	ExpiresAt string `json:"expiresAt,omitempty"`
}

type AckMessage struct {
	ID    string `json:"id"`
	Lease string `json:"lease"`
}

type AckBatchResult struct {
	Acknowledged int      `json:"acknowledged"`
	Lost         []string `json:"lost"`
}

type ReplayRequest struct {
	ID  string   `json:"id,omitempty"`
	IDs []string `json:"ids,omitempty"`
	All bool     `json:"all,omitempty"`
}

type ReplayResult struct {
	Replayed int64    `json:"replayed"`
	NotFound []string `json:"notFound"`
}

type PurgeResult struct {
	Purged int64 `json:"purged"`
	More   bool  `json:"more,omitempty"`
}

type DeleteQueueResult struct {
	Name            string `json:"name"`
	Deleted         bool   `json:"deleted"`
	DeletedMessages int64  `json:"deletedMessages"`
}

type NativeQueue struct {
	db           *Database
	name         string
	err          error
	base         string
	sendPath     string
	batchPath    string
	receivePath  string
	ackPath      string
	ackBatchPath string
	retryPath    string
	extendPath   string
	noAutoBatch  bool
}

func (q *NativeQueue) WithAutoBatch(enabled bool) *NativeQueue {
	cp := *q
	cp.noAutoBatch = !enabled
	return &cp
}

func (q *NativeQueue) usesAutoBatch(ctx context.Context) bool {
	return !q.noAutoBatch && q.db.t.cfg.autoBatch && q.db.t.queueBatcher != nil && requestOptionsFrom(ctx) == nil
}

type queueSendWire struct {
	Body            json.RawMessage `json:"body"`
	DelayMs         *int64          `json:"delayMs,omitempty"`
	DeliverAt       string          `json:"deliverAt,omitempty"`
	DeduplicationID string          `json:"deduplicationId,omitempty"`
	Group           string          `json:"group,omitempty"`
	Tenant          string          `json:"tenant,omitempty"`
	OnDuplicate     string          `json:"onDuplicate,omitempty"`
	Priority        int             `json:"priority,omitempty"`
	ExpiresInMs     int64           `json:"expiresInMs,omitempty"`
}

type queueConfigWire struct {
	MaxAttempts          *int            `json:"maxAttempts,omitempty"`
	VisibilitySeconds    *int            `json:"visibilitySeconds,omitempty"`
	Paused               *bool           `json:"paused,omitempty"`
	DeduplicationSeconds *int            `json:"deduplicationSeconds,omitempty"`
	ContentDeduplication *bool           `json:"contentDeduplication,omitempty"`
	DropExpired          *bool           `json:"dropExpired,omitempty"`
	MaxInFlight          *int            `json:"maxInFlight,omitempty"`
	RateLimit            *QueueRateLimit `json:"rateLimit,omitempty"`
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
	Error             string `json:"error,omitempty"`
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
	err := checkResourceName("Queue", name)
	q := &NativeQueue{db: db, name: name, err: err}
	if err == nil && db.baseErr == nil {
		base := db.base + "/queues/" + name
		q.base = base
		q.sendPath = base + "/send"
		q.batchPath = base + "/batch"
		q.receivePath = base + "/receive"
		q.ackPath = base + "/ack"
		q.ackBatchPath = base + "/ack/batch"
		q.retryPath = base + "/retry"
		q.extendPath = base + "/extend"
	}
	return q
}

type QueueImportResult struct {
	Queues            int64 `json:"queues"`
	MessagesImported  int64 `json:"messagesImported"`
	MessagesSkipped   int64 `json:"messagesSkipped"`
	DedupKeysImported int64 `json:"dedupKeysImported"`
	DedupKeysSkipped  int64 `json:"dedupKeysSkipped"`
}

func (db *Database) ExportQueues(ctx context.Context) (io.ReadCloser, error) {
	path, err := db.path("export", "queues")
	if err != nil {
		return nil, err
	}
	resp, err := db.t.stream(ctx, &call{method: http.MethodGet, path: path, long: true, accept: "application/x-ndjson"})
	if err != nil {
		return nil, err
	}
	return resp.Body, nil
}

func (db *Database) ImportQueues(ctx context.Context, ndjson io.Reader) (*QueueImportResult, error) {
	path, err := db.path("queues", "import")
	if err != nil {
		return nil, err
	}
	if ndjson == nil {
		return nil, validationError("A queue export is required.")
	}
	return fetchJSON[QueueImportResult](ctx, db.t, &call{method: http.MethodPost, path: path, body: ndjson, contentType: "application/x-ndjson", contentLength: -1})
}

func (db *Database) ListQueues(ctx context.Context, opts *QueueListOptions) (*QueueListPage, error) {
	path, err := db.path("queues")
	if err != nil {
		return nil, err
	}
	var q queryParams
	if opts != nil {
		if opts.Limit != nil {
			if *opts.Limit < 1 || *opts.Limit > 100 {
				return nil, validationError("limit must be between 1 and 100.")
			}
			q.addInt("limit", opts.Limit)
		}
		if opts.Cursor != "" {
			q.add("cursor", opts.Cursor)
		}
	}
	return fetchJSON[QueueListPage](ctx, db.t, &call{method: http.MethodGet, path: path, query: &q})
}

func (q *NativeQueue) Name() string {
	return q.name
}

func (q *NativeQueue) basePath() (string, error) {
	if q.err != nil {
		return "", q.err
	}
	if q.base != "" {
		return q.base, nil
	}
	return q.db.path("queues", q.name)
}

func (q *NativeQueue) path(action string) (string, error) {
	if q.err != nil {
		return "", q.err
	}
	if q.base != "" {
		return q.base + "/" + action, nil
	}
	return q.db.path("queues", q.name, action)
}

func (q *NativeQueue) Get(ctx context.Context) (*QueueStats, error) {
	path, err := q.basePath()
	if err != nil {
		return nil, err
	}
	return fetchJSON[QueueStats](ctx, q.db.t, &call{method: http.MethodGet, path: path})
}

func (q *NativeQueue) GetWithDeadReasons(ctx context.Context) (*QueueStats, error) {
	path, err := q.basePath()
	if err != nil {
		return nil, err
	}
	var query queryParams
	query.add("deadReasons", "true")
	return fetchJSON[QueueStats](ctx, q.db.t, &call{method: http.MethodGet, path: path, query: &query})
}

func (q *NativeQueue) Configure(ctx context.Context, cfg QueueConfig) (*QueueStats, error) {
	path, err := q.basePath()
	if err != nil {
		return nil, err
	}
	body := queueConfigWire{MaxAttempts: cfg.MaxAttempts, Paused: cfg.Paused, ContentDeduplication: cfg.ContentDeduplication, DropExpired: cfg.DropExpired, MaxInFlight: cfg.MaxInFlight, RateLimit: cfg.RateLimit}
	if cfg.Deduplication != 0 {
		if cfg.Deduplication < time.Second || cfg.Deduplication > MaxQueueDelay {
			return nil, validationError("deduplication must be between 1s and 7 days.")
		}
		seconds := int((cfg.Deduplication + time.Second - 1) / time.Second)
		body.DeduplicationSeconds = &seconds
	}
	if cfg.MaxInFlight != nil && *cfg.MaxInFlight < 0 {
		return nil, validationError("maxInFlight must not be negative; 0 removes the limit.")
	}
	if cfg.RateLimit != nil && (cfg.RateLimit.Messages < 0 || cfg.RateLimit.Seconds < 0 || cfg.RateLimit.Seconds > 3600) {
		return nil, validationError("A rate limit has at least 0 messages in 1 to 3600 seconds; 0 messages removes the limit.")
	}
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
	return fetchJSON[QueueStats](ctx, q.db.t, &call{method: http.MethodPatch, path: path, json: &body})
}

func (q *NativeQueue) Delete(ctx context.Context, force bool) (*DeleteQueueResult, error) {
	path, err := q.basePath()
	if err != nil {
		return nil, err
	}
	var params queryParams
	if force {
		params.add("force", "true")
	}
	return fetchJSON[DeleteQueueResult](ctx, q.db.t, &call{method: http.MethodDelete, path: path, query: &params})
}

func (q *NativeQueue) Send(ctx context.Context, body any, opts *SendOptions) (*SentMessage, error) {
	path := q.sendPath
	batchPath := q.batchPath
	if path == "" || batchPath == "" {
		var err error
		if path, err = q.path("send"); err != nil {
			return nil, err
		}
		if batchPath, err = q.path("batch"); err != nil {
			return nil, err
		}
	}
	msg := QueueMessage{Body: body}
	if opts != nil {
		msg.SendOptions = *opts
	}
	buf := getBuffer()
	defer putBuffer(buf)
	if err := encodeQueueSendInto(buf, msg); err != nil {
		return nil, err
	}
	idem := msg.DeduplicationID != "" && !msg.ReplaceDuplicate
	if q.usesAutoBatch(ctx) && buf.Len() <= maxAutoBatchBodyBytes {
		return q.db.t.queueBatcher.send(ctx, path, batchPath, idem, buf.Bytes())
	}
	var out *SentMessage
	err := q.db.t.doRaw(ctx, &call{method: http.MethodPost, path: path, rawJSON: buf.Bytes(), idem: idem}, func(data []byte, status int) error {
		var derr error
		out, derr = decodeFastSentMessage(data, status)
		return derr
	})
	return out, err
}

func (q *NativeQueue) SendBatch(ctx context.Context, messages []QueueMessage) ([]SentMessage, error) {
	path := q.batchPath
	if path == "" {
		var err error
		if path, err = q.path("batch"); err != nil {
			return nil, err
		}
	}
	if len(messages) == 0 || len(messages) > MaxQueueBatchMessages {
		return nil, validationError("A queue batch must contain 1 to " + strconv.Itoa(MaxQueueBatchMessages) + " messages.")
	}
	allIdem := true
	for i := range messages {
		if messages[i].DeduplicationID == "" || messages[i].ReplaceDuplicate {
			allIdem = false
			break
		}
	}
	buf := getBuffer()
	defer putBuffer(buf)
	if err := encodeQueueBatchInto(buf, messages); err != nil {
		return nil, err
	}
	var out []SentMessage
	err := q.db.t.doRaw(ctx, &call{method: http.MethodPost, path: path, rawJSON: buf.Bytes(), idem: allIdem}, func(data []byte, status int) error {
		var derr error
		out, derr = decodeFastSentBatch(data, status, len(messages))
		return derr
	})
	return out, err
}

func (q *NativeQueue) Ack(ctx context.Context, id, lease string) (*LeaseResult, error) {
	path := q.ackPath
	batchPath := q.ackBatchPath
	if path == "" || batchPath == "" {
		var err error
		if path, err = q.path("ack"); err != nil {
			return nil, err
		}
		if batchPath, err = q.path("ack/batch"); err != nil {
			return nil, err
		}
	}
	if id == "" || lease == "" {
		return nil, validationError("Message id and lease are required.")
	}
	if q.usesAutoBatch(ctx) {
		return q.db.t.queueBatcher.ack(ctx, path, batchPath, id, lease)
	}
	var scratch [160]byte
	raw := appendQueueAck(scratch[:0], id, lease)
	var out *LeaseResult
	err := q.db.t.doRaw(ctx, &call{method: http.MethodPost, path: path, rawJSON: raw}, func(data []byte, status int) error {
		var derr error
		out, derr = decodeFastLeaseResult(data, status)
		return derr
	})
	return out, err
}

func (q *NativeQueue) AckBatch(ctx context.Context, messages []AckMessage) (*AckBatchResult, error) {
	path := q.ackBatchPath
	if path == "" {
		var err error
		if path, err = q.path("ack/batch"); err != nil {
			return nil, err
		}
	}
	if err := checkLeases(messages); err != nil {
		return nil, err
	}
	buf := getBuffer()
	defer putBuffer(buf)
	raw := appendQueueAckBatch(buf.AvailableBuffer(), messages)
	var out *AckBatchResult
	err := q.db.t.doRaw(ctx, &call{method: http.MethodPost, path: path, rawJSON: raw}, func(data []byte, status int) error {
		var derr error
		out, derr = decodeFastAckBatch(data, status)
		return derr
	})
	return out, err
}

func (q *NativeQueue) Retry(ctx context.Context, id, lease string, delay time.Duration, errText string) (*LeaseResult, error) {
	wire := queueLeaseWire{ID: id, Lease: lease, Error: errText}
	if delay < 0 {
		return nil, validationError("Retry delay must not be negative.")
	}
	if delay > 0 {
		ms := ceilMillis(delay)
		wire.DelayMs = &ms
	}
	return q.leaseFast(ctx, q.retryPath, "retry", wire)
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
	return q.leaseFast(ctx, q.extendPath, "extend", wire)
}

func (q *NativeQueue) ListMessages(ctx context.Context, opts *BrowseOptions) (*QueueMessagesPage, error) {
	path, err := q.path("messages")
	if err != nil {
		return nil, err
	}
	var params queryParams
	state := "ready"
	if opts != nil {
		if opts.State != "" {
			state = opts.State
		}
		if opts.Limit != nil {
			if *opts.Limit < 1 || *opts.Limit > 100 {
				return nil, validationError("limit must be between 1 and 100.")
			}
			params.addInt("limit", opts.Limit)
		}
		if opts.Cursor != "" {
			params.add("cursor", opts.Cursor)
		}
	}
	if state != "ready" && state != "delayed" && state != "in_flight" && state != "dead" {
		return nil, validationError("state must be one of ready, delayed, in_flight or dead.")
	}
	params.add("state", state)
	return fetchJSON[QueueMessagesPage](ctx, q.db.t, &call{method: http.MethodGet, path: path, query: &params})
}

func (q *NativeQueue) GetMessage(ctx context.Context, id string) (*QueueMessageInfo, error) {
	if q.err != nil {
		return nil, q.err
	}
	if id == "" {
		return nil, validationError("Message id is required.")
	}
	path, err := q.db.path("queues", q.name, "messages", id)
	if err != nil {
		return nil, err
	}
	return fetchJSON[QueueMessageInfo](ctx, q.db.t, &call{method: http.MethodGet, path: path})
}

func (q *NativeQueue) Replay(ctx context.Context, req ReplayRequest) (*ReplayResult, error) {
	path, err := q.path("replay")
	if err != nil {
		return nil, err
	}
	modes := 0
	if req.ID != "" {
		modes++
	}
	if req.IDs != nil {
		modes++
	}
	if req.All {
		modes++
	}
	if modes != 1 {
		return nil, validationError("Supply exactly one of id, ids or all: true.")
	}
	if req.IDs != nil {
		if err := validateQueueReplayIDs(req.IDs); err != nil {
			return nil, err
		}
	}
	return fetchJSON[ReplayResult](ctx, q.db.t, &call{method: http.MethodPost, path: path, json: &req})
}

func (q *NativeQueue) Purge(ctx context.Context, state string) (*PurgeResult, error) {
	path, err := q.path("purge")
	if err != nil {
		return nil, err
	}
	if state != "ready" && state != "delayed" && state != "dead" {
		return nil, validationError("state must be one of ready, delayed or dead.")
	}
	body := struct {
		State string `json:"state"`
	}{State: state}
	return fetchJSON[PurgeResult](ctx, q.db.t, &call{method: http.MethodPost, path: path, json: &body})
}

func (q *NativeQueue) PurgeDead(ctx context.Context, olderThan time.Duration, limit int) (*PurgeResult, error) {
	path, err := q.path("purge")
	if err != nil {
		return nil, err
	}
	if olderThan < time.Second || olderThan > 366*24*time.Hour {
		return nil, validationError("olderThan must be between 1 second and 366 days.")
	}
	if limit < 0 || limit > 100_000 {
		return nil, validationError("limit must be between 1 and 100000, or 0 for no limit.")
	}
	body := struct {
		State            string `json:"state"`
		OlderThanSeconds int    `json:"olderThanSeconds"`
		Limit            int    `json:"limit,omitempty"`
	}{State: "dead", OlderThanSeconds: int((olderThan + time.Second - 1) / time.Second), Limit: limit}
	return fetchJSON[PurgeResult](ctx, q.db.t, &call{method: http.MethodPost, path: path, json: &body})
}

func (q *NativeQueue) leaseFast(ctx context.Context, cached, action string, wire queueLeaseWire) (*LeaseResult, error) {
	path := cached
	if path == "" {
		var err error
		if path, err = q.path(action); err != nil {
			return nil, err
		}
	}
	if wire.ID == "" || wire.Lease == "" {
		return nil, validationError("Message id and lease are required.")
	}
	buf := getBuffer()
	defer putBuffer(buf)
	raw := appendQueueLease(buf.AvailableBuffer(), wire)
	var out *LeaseResult
	err := q.db.t.doRaw(ctx, &call{method: http.MethodPost, path: path, rawJSON: raw}, func(data []byte, status int) error {
		var derr error
		out, derr = decodeFastLeaseResult(data, status)
		return derr
	})
	return out, err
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

func validateSendOptions(opts SendOptions) error {
	if opts.Delay < 0 || opts.Delay > MaxQueueDelay {
		return validationError("Queue message delay must be between 0 and 7 days.")
	}
	if opts.Delay > 0 && opts.DeliverAt != nil {
		return validationError("Set either a delay or deliverAt, not both.")
	}
	if len(opts.DeduplicationID) > MaxQueueMetadataLength {
		return validationError("deduplicationId must be at most " + strconv.Itoa(MaxQueueMetadataLength) + " characters.")
	}
	if len(opts.Group) > MaxQueueMetadataLength {
		return validationError("group must be at most " + strconv.Itoa(MaxQueueMetadataLength) + " characters.")
	}
	if len(opts.Tenant) > MaxQueueMetadataLength {
		return validationError("tenant must be at most " + strconv.Itoa(MaxQueueMetadataLength) + " characters.")
	}
	if opts.Priority < 0 || opts.Priority > MaxQueuePriority {
		return validationError("priority must be between 0 and " + strconv.Itoa(MaxQueuePriority) + ".")
	}
	if opts.Priority > 0 && (opts.Group != "" || opts.Tenant != "") {
		return validationError("A message with a group or tenant cannot have a priority.")
	}
	if opts.ExpiresIn != 0 && (opts.ExpiresIn < time.Second || opts.ExpiresIn > MaxQueueExpiry) {
		return validationError("expiresIn must be between 1s and 14 days.")
	}
	if opts.ReplaceDuplicate && opts.DeduplicationID == "" {
		return validationError("Replacing a duplicate needs a deduplicationId.")
	}
	return nil
}

func encodeQueueMessage(msg QueueMessage) (*queueSendWire, error) {
	if err := validateSendOptions(msg.SendOptions); err != nil {
		return nil, err
	}
	raw, err := marshalJSON(msg.Body)
	if err != nil {
		return nil, invalidDocumentError("Queue message body could not be encoded as JSON: " + err.Error())
	}
	if len(raw) > MaxQueueBodyBytes {
		return nil, validationError("Queue message bodies must be at most 256 KiB.")
	}
	wire := &queueSendWire{Body: raw, DeduplicationID: msg.DeduplicationID, Group: msg.Group, Tenant: msg.Tenant, Priority: msg.Priority, ExpiresInMs: ceilMillis(msg.ExpiresIn)}
	if msg.ReplaceDuplicate {
		wire.OnDuplicate = "replace"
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
