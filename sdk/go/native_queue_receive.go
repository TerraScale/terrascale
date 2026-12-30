package terrascale

import (
	"context"
	"net/http"
	"strconv"
	"time"
)

type QueueExchange struct {
	Messages     []QueueDelivery `json:"messages"`
	Acknowledged int             `json:"acknowledged"`
	Lost         []string        `json:"lost"`
}

func (q *NativeQueue) Receive(ctx context.Context, opts *ReceiveOptions) ([]QueueDelivery, error) {
	var out []QueueDelivery
	err := q.receive(ctx, nil, opts, func(data []byte, status, hint int) error {
		var derr error
		out, derr = decodeFastReceive(data, status, hint)
		return derr
	})
	return out, err
}

func (q *NativeQueue) AckAndReceive(ctx context.Context, messages []AckMessage, opts *ReceiveOptions) (*QueueExchange, error) {
	if len(messages) > MaxQueueBatchMessages {
		return nil, validationError("An ack batch must contain at most " + strconv.Itoa(MaxQueueBatchMessages) + " messages.")
	}
	for i := range messages {
		if messages[i].ID == "" || messages[i].Lease == "" {
			return nil, validationError("Message id and lease are required.")
		}
	}
	var out QueueExchange
	err := q.receive(ctx, messages, opts, func(data []byte, status, _ int) error {
		if derr := unmarshalExact(data, &out); derr != nil {
			return parseError("Failed to decode the received messages: "+derr.Error(), status, derr)
		}
		return nil
	})
	if err != nil {
		return nil, err
	}
	return &out, nil
}

func (q *NativeQueue) receive(ctx context.Context, acks []AckMessage, opts *ReceiveOptions, decode func(data []byte, status, hint int) error) error {
	path := q.receivePath
	if path == "" {
		var err error
		if path, err = q.path("receive"); err != nil {
			return err
		}
	}
	var limit *int
	var wait time.Duration
	var visSeconds int
	var grace time.Duration
	hint := 1
	if opts != nil {
		if opts.Limit != nil {
			if *opts.Limit < 1 || *opts.Limit > MaxQueueReceiveLimit {
				return validationError("limit must be between 1 and " + strconv.Itoa(MaxQueueReceiveLimit) + ".")
			}
			limit = opts.Limit
			hint = *opts.Limit
		}
		if opts.Wait < 0 || opts.Wait > MaxQueueWait {
			return validationError("wait must be between 0 and 30s.")
		}
		if opts.Wait > 0 {
			wait = opts.Wait
			grace = opts.Wait
		}
		if opts.Visibility != 0 {
			seconds, err := visibilitySeconds(opts.Visibility)
			if err != nil {
				return err
			}
			visSeconds = seconds
		}
	}
	var scratch [96]byte
	raw := appendQueueReceive(scratch[:0], limit, wait, visSeconds, acks)
	return q.db.t.doRaw(ctx, &call{method: http.MethodPost, path: path, rawJSON: raw, grace: grace}, func(data []byte, status int) error {
		return decode(data, status, hint)
	})
}

type ReleaseResult struct {
	Released int      `json:"released"`
	Lost     []string `json:"lost"`
}

func checkLeases(messages []AckMessage) error {
	if len(messages) == 0 || len(messages) > MaxQueueBatchMessages {
		return validationError("One call takes 1 to " + strconv.Itoa(MaxQueueBatchMessages) + " messages.")
	}
	for i := range messages {
		if messages[i].ID == "" || messages[i].Lease == "" {
			return validationError("Message id and lease are required.")
		}
	}
	return nil
}

func (q *NativeQueue) Release(ctx context.Context, messages []AckMessage) (*ReleaseResult, error) {
	path, err := q.path("release")
	if err != nil {
		return nil, err
	}
	if err := checkLeases(messages); err != nil {
		return nil, err
	}
	var out ReleaseResult
	raw := appendQueueAckBatch(nil, messages)
	if err := q.db.t.do(ctx, &call{method: http.MethodPost, path: path, rawJSON: raw}, &out); err != nil {
		return nil, err
	}
	return &out, nil
}
