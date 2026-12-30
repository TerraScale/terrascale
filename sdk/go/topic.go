package terrascale

import (
	"context"
	"encoding/json"
	"net/http"
	"strconv"
)

type TopicFilter map[string]any

type TopicSubscriber struct {
	Queue  string          `json:"queue"`
	Filter json.RawMessage `json:"filter,omitempty"`
}

type QueueTopic struct {
	Topic  string            `json:"topic"`
	Queues []TopicSubscriber `json:"queues"`
}

type TopicDelivery struct {
	Queue     string `json:"queue"`
	ID        string `json:"id"`
	Duplicate bool   `json:"duplicate"`
}

type TopicPublished struct {
	Queues []TopicDelivery `json:"queues"`
}

type Topic struct {
	db   *Database
	name string
	err  error
}

func (db *Database) Topic(name string) *Topic {
	return &Topic{db: db, name: name, err: checkResourceName("Topic", name)}
}

func (db *Database) ListTopics(ctx context.Context) ([]QueueTopic, error) {
	path, err := db.path("topics")
	if err != nil {
		return nil, err
	}
	page, err := fetchJSON[struct {
		Topics []QueueTopic `json:"topics"`
	}](ctx, db.t, &call{method: http.MethodGet, path: path})
	if err != nil {
		return nil, err
	}
	return page.Topics, nil
}

func (t *Topic) Name() string {
	return t.name
}

func (t *Topic) path(parts ...string) (string, error) {
	if t.err != nil {
		return "", t.err
	}
	return t.db.path(append([]string{"topics", t.name}, parts...)...)
}

func (t *Topic) Get(ctx context.Context) (*QueueTopic, error) {
	path, err := t.path()
	if err != nil {
		return nil, err
	}
	return fetchJSON[QueueTopic](ctx, t.db.t, &call{method: http.MethodGet, path: path})
}

func (t *Topic) Publish(ctx context.Context, body any, opts *SendOptions) (*TopicPublished, error) {
	path, err := t.path("publish")
	if err != nil {
		return nil, err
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
	return fetchJSON[TopicPublished](ctx, t.db.t, &call{method: http.MethodPost, path: path, rawJSON: buf.Bytes(), idem: msg.DeduplicationID != "" && !msg.ReplaceDuplicate})
}

func (t *Topic) PublishBatch(ctx context.Context, messages []QueueMessage) ([]TopicPublished, error) {
	path, err := t.path("batch")
	if err != nil {
		return nil, err
	}
	if len(messages) == 0 || len(messages) > MaxTopicBatchMessages {
		return nil, validationError("A topic batch must contain 1 to " + strconv.Itoa(MaxTopicBatchMessages) + " messages.")
	}
	buf := getBuffer()
	defer putBuffer(buf)
	if err := encodeQueueBatchInto(buf, messages); err != nil {
		return nil, err
	}
	out, err := fetchJSON[struct {
		Messages []TopicPublished `json:"messages"`
	}](ctx, t.db.t, &call{method: http.MethodPost, path: path, rawJSON: buf.Bytes()})
	if err != nil {
		return nil, err
	}
	return out.Messages, nil
}

func (t *Topic) Subscribe(ctx context.Context, queue string, filter TopicFilter) (*QueueStats, error) {
	path, err := t.queuePath(queue)
	if err != nil {
		return nil, err
	}
	body := struct {
		Filter TopicFilter `json:"filter,omitempty"`
	}{Filter: filter}
	return fetchJSON[QueueStats](ctx, t.db.t, &call{method: http.MethodPut, path: path, json: &body})
}

func (t *Topic) Unsubscribe(ctx context.Context, queue string) (*QueueStats, error) {
	path, err := t.queuePath(queue)
	if err != nil {
		return nil, err
	}
	return fetchJSON[QueueStats](ctx, t.db.t, &call{method: http.MethodDelete, path: path})
}

func (t *Topic) queuePath(queue string) (string, error) {
	if err := checkResourceName("Queue", queue); err != nil {
		return "", err
	}
	return t.path("queues", queue)
}

func (q *NativeQueue) Cancel(ctx context.Context, id string) (*LeaseResult, error) {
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
	return fetchJSON[LeaseResult](ctx, q.db.t, &call{method: http.MethodDelete, path: path})
}

func (q *NativeQueue) Pause(ctx context.Context) (*QueueStats, error) {
	paused := true
	return q.Configure(ctx, QueueConfig{Paused: &paused})
}

func (q *NativeQueue) Resume(ctx context.Context) (*QueueStats, error) {
	paused := false
	return q.Configure(ctx, QueueConfig{Paused: &paused})
}
