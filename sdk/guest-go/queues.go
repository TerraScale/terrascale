package ts

import "encoding/json"

type QueueSendOptions struct {
	DelaySeconds float64
	DedupeKey    string
}

type QueueSendResult struct {
	ID           string `json:"id"`
	VisibleAt    string `json:"visibleAt,omitempty"`
	Deduplicated bool   `json:"deduplicated,omitempty"`
	State        string `json:"state,omitempty"`
}

type QueueMessage struct {
	ID          string          `json:"id"`
	Queue       string          `json:"queue"`
	Payload     json.RawMessage `json:"payload"`
	Attempt     int             `json:"attempt"`
	MaxAttempts int             `json:"maxAttempts"`
	EnqueuedAt  string          `json:"enqueuedAt"`
	ExpiresAt   string          `json:"expiresAt"`
	Lease       string          `json:"lease"`
	Key         string          `json:"key,omitempty"`
	LastError   string          `json:"lastError,omitempty"`
}

func (m *QueueMessage) DecodePayload(dst any) error {
	if m == nil || len(m.Payload) == 0 {
		return nil
	}
	return json.Unmarshal(m.Payload, dst)
}

type queueReceiveResult struct {
	Messages []QueueMessage `json:"messages"`
}

type QueueRetryResult struct {
	ID           string `json:"id"`
	Retried      bool   `json:"retried"`
	Attempt      int    `json:"attempt,omitempty"`
	VisibleAt    string `json:"visibleAt,omitempty"`
	DeadLettered bool   `json:"deadLettered,omitempty"`
	Reason       string `json:"reason,omitempty"`
	Attempts     int    `json:"attempts,omitempty"`
}

type QueueExtendResult struct {
	ID        string `json:"id"`
	Lease     string `json:"lease"`
	ExpiresAt string `json:"expiresAt"`
}

type QueueClient struct{}

var Queues = QueueClient{}

func (QueueClient) Send(queue string, payload any, opts *QueueSendOptions) (*QueueSendResult, error) {
	fields := map[string]any{
		"queue":   queue,
		"payload": payload,
	}
	if opts != nil {
		if opts.DelaySeconds > 0 {
			fields["delaySeconds"] = opts.DelaySeconds
		}
		if opts.DedupeKey != "" {
			fields["dedupeKey"] = opts.DedupeKey
		}
	}
	res, _, err := callHost[QueueSendResult](ModuleQueues, withOp("send", fields), nil)
	if err != nil {
		return nil, err
	}
	return &res, nil
}

func (QueueClient) Receive(queue string, max int, leaseSeconds float64) ([]QueueMessage, error) {
	fields := map[string]any{
		"queue": queue,
	}
	if max > 0 {
		fields["max"] = max
	}
	if leaseSeconds > 0 {
		fields["leaseSeconds"] = leaseSeconds
	}
	res, _, err := callHost[queueReceiveResult](ModuleQueues, withOp("receive", fields), nil)
	if err != nil {
		return nil, err
	}
	return res.Messages, nil
}

func (QueueClient) Ack(queue, id, lease string) error {
	fields := map[string]any{
		"queue": queue,
		"id":    id,
		"lease": lease,
	}
	_, _, err := callHostRaw(ModuleQueues, withOp("ack", fields), nil)
	return err
}

func (QueueClient) Retry(queue, id, lease string, delaySeconds *float64, reason string) (*QueueRetryResult, error) {
	fields := map[string]any{
		"queue": queue,
		"id":    id,
		"lease": lease,
	}
	if delaySeconds != nil {
		fields["delaySeconds"] = *delaySeconds
	}
	if reason != "" {
		fields["error"] = reason
	}
	res, _, err := callHost[QueueRetryResult](ModuleQueues, withOp("retry", fields), nil)
	if err != nil {
		return nil, err
	}
	return &res, nil
}

func (QueueClient) DeadLetter(queue, id, lease, reason string) error {
	fields := map[string]any{
		"queue": queue,
		"id":    id,
		"lease": lease,
	}
	if reason != "" {
		fields["reason"] = reason
	}
	_, _, err := callHostRaw(ModuleQueues, withOp("deadLetter", fields), nil)
	return err
}

func (QueueClient) Extend(queue, id, lease string, leaseSeconds float64) (*QueueExtendResult, error) {
	fields := map[string]any{
		"queue":        queue,
		"id":           id,
		"lease":        lease,
		"leaseSeconds": leaseSeconds,
	}
	res, _, err := callHost[QueueExtendResult](ModuleQueues, withOp("extend", fields), nil)
	if err != nil {
		return nil, err
	}
	return &res, nil
}
