package terrascale

import (
	"bytes"
	"context"
	"encoding/json"
	"io"
	"strconv"
	"time"
)

func (c *call) encodeBody() (io.Reader, bool, error) {
	if c.rawJSON != nil {
		return bytes.NewReader(c.rawJSON), true, nil
	}
	if c.json != nil {
		encoded, err := marshalJSON(c.json)
		if err != nil {
			return nil, false, invalidRequestError("Failed to encode request body: "+err.Error(), err)
		}
		return bytes.NewReader(encoded), true, nil
	}
	return c.body, false, nil
}

func (t *transport) doRaw(ctx context.Context, c *call, decode func(body []byte, status int) error) error {
	resp, ctl, err := t.send(ctx, c, mediaJSON)
	if err != nil {
		return err
	}
	if resp.StatusCode < 200 || resp.StatusCode > 299 {
		failure := t.errorResponse(resp, ctl, c.idempotent(), c.atomicWrite)
		ctl.release()
		return failure
	}
	buf, err := t.readBody(resp, ctl, 0)
	ctl.release()
	if err != nil {
		return rtSdkError(err).markOutcome(c.idempotent())
	}
	defer putBuffer(buf)
	data := buf.Bytes()
	if isBlankJSON(data) {
		return NewSdkError(KindParse, CodeEmptyResponse, "Expected a JSON response body but the body was empty.", resp.StatusCode, nil)
	}
	return decode(data, resp.StatusCode)
}

func appendEncodedBody(b []byte, enc *json.Encoder, buf *bytes.Buffer, v any) ([]byte, int, error) {
	if raw, ok := v.(json.RawMessage); ok {
		trimmed := bytes.TrimSpace(raw)
		if len(trimmed) == 0 {
			return append(b, "null"...), 4, nil
		}
		if !json.Valid(trimmed) {
			return nil, 0, invalidDocumentError("Queue message body is not valid JSON.")
		}
		return append(b, trimmed...), len(trimmed), nil
	}
	if raw, ok := v.([]byte); ok {
		encoded, err := marshalJSON(raw)
		if err != nil {
			return nil, 0, err
		}
		return append(b, encoded...), len(encoded), nil
	}
	buf.Reset()
	if err := enc.Encode(v); err != nil {
		return nil, 0, err
	}
	data := buf.Bytes()
	if n := len(data); n > 0 && data[n-1] == '\n' {
		data = data[:n-1]
	}
	return append(b, data...), len(data), nil
}

func encodeQueueSendInto(out *bytes.Buffer, msg QueueMessage) error {
	if err := validateSendOptions(msg.SendOptions); err != nil {
		return err
	}
	tmp := getBuffer()
	defer putBuffer(tmp)
	enc := json.NewEncoder(tmp)
	enc.SetEscapeHTML(false)
	b := append(out.AvailableBuffer(), `{"body":`...)
	var bodyLen int
	var err error
	b, bodyLen, err = appendEncodedBody(b, enc, tmp, msg.Body)
	if err != nil {
		if _, ok := AsSdkError(err); ok {
			return err
		}
		return invalidDocumentError("Queue message body could not be encoded as JSON: " + err.Error())
	}
	if bodyLen > MaxQueueBodyBytes {
		return validationError("Queue message bodies must be at most 256 KiB.")
	}
	if msg.Delay > 0 {
		b = append(b, `,"delayMs":`...)
		b = strconv.AppendInt(b, ceilMillis(msg.Delay), 10)
	}
	if msg.DeliverAt != nil {
		b = append(b, `,"deliverAt":`...)
		b = appendJSONString(b, FormatTime(*msg.DeliverAt))
	}
	if msg.DeduplicationID != "" {
		b = append(b, `,"deduplicationId":`...)
		b = appendJSONString(b, msg.DeduplicationID)
	}
	if msg.Group != "" {
		b = append(b, `,"group":`...)
		b = appendJSONString(b, msg.Group)
	}
	if msg.Tenant != "" {
		b = append(b, `,"tenant":`...)
		b = appendJSONString(b, msg.Tenant)
	}
	b = appendDeliveryOptions(b, &msg.SendOptions)
	b = append(b, '}')
	out.Reset()
	_, _ = out.Write(b)
	return nil
}

func appendDeliveryOptions(b []byte, opts *SendOptions) []byte {
	if opts.ReplaceDuplicate {
		b = append(b, `,"onDuplicate":"replace"`...)
	}
	if opts.Priority > 0 {
		b = append(b, `,"priority":`...)
		b = strconv.AppendInt(b, int64(opts.Priority), 10)
	}
	if opts.ExpiresIn > 0 {
		b = append(b, `,"expiresInMs":`...)
		b = strconv.AppendInt(b, ceilMillis(opts.ExpiresIn), 10)
	}
	return b
}

func encodeQueueBatchInto(out *bytes.Buffer, messages []QueueMessage) error {
	tmp := getBuffer()
	defer putBuffer(tmp)
	enc := json.NewEncoder(tmp)
	enc.SetEscapeHTML(false)
	b := append(out.AvailableBuffer(), `{"messages":[`...)
	for i := range messages {
		msg := &messages[i]
		if err := validateSendOptions(msg.SendOptions); err != nil {
			return err
		}
		if i > 0 {
			b = append(b, ',')
		}
		b = append(b, `{"body":`...)
		var bodyLen int
		var err error
		b, bodyLen, err = appendEncodedBody(b, enc, tmp, msg.Body)
		if err != nil {
			if _, ok := AsSdkError(err); ok {
				return err
			}
			return invalidDocumentError("Queue message body could not be encoded as JSON: " + err.Error())
		}
		if bodyLen > MaxQueueBodyBytes {
			return validationError("Queue message bodies must be at most 256 KiB.")
		}
		if msg.Delay > 0 {
			b = append(b, `,"delayMs":`...)
			b = strconv.AppendInt(b, ceilMillis(msg.Delay), 10)
		}
		if msg.DeliverAt != nil {
			b = append(b, `,"deliverAt":`...)
			b = appendJSONString(b, FormatTime(*msg.DeliverAt))
		}
		if msg.DeduplicationID != "" {
			b = append(b, `,"deduplicationId":`...)
			b = appendJSONString(b, msg.DeduplicationID)
		}
		if msg.Group != "" {
			b = append(b, `,"group":`...)
			b = appendJSONString(b, msg.Group)
		}
		if msg.Tenant != "" {
			b = append(b, `,"tenant":`...)
			b = appendJSONString(b, msg.Tenant)
		}
		b = appendDeliveryOptions(b, &msg.SendOptions)
		b = append(b, '}')
	}
	b = append(b, ']', '}')
	out.Reset()
	_, _ = out.Write(b)
	return nil
}

func appendQueueReceive(b []byte, limit *int, wait time.Duration, visSeconds int, acks []AckMessage) []byte {
	b = append(b, '{')
	wrote := false
	if limit != nil {
		b = append(b, `"limit":`...)
		b = strconv.AppendInt(b, int64(*limit), 10)
		wrote = true
	}
	if wait > 0 {
		if wrote {
			b = append(b, ',')
		}
		b = append(b, `"waitMs":`...)
		b = strconv.AppendInt(b, ceilMillis(wait), 10)
		wrote = true
	}
	if visSeconds > 0 {
		if wrote {
			b = append(b, ',')
		}
		b = append(b, `"visibilitySeconds":`...)
		b = strconv.AppendInt(b, int64(visSeconds), 10)
		wrote = true
	}
	if len(acks) > 0 {
		if wrote {
			b = append(b, ',')
		}
		b = append(b, `"ack":`...)
		b = appendLeases(b, acks)
	}
	return append(b, '}')
}

func appendQueueAck(b []byte, id, lease string) []byte {
	b = append(b, `{"id":`...)
	b = appendJSONString(b, id)
	b = append(b, `,"lease":`...)
	b = appendJSONString(b, lease)
	return append(b, '}')
}

func appendQueueLease(b []byte, wire queueLeaseWire) []byte {
	b = append(b, `{"id":`...)
	b = appendJSONString(b, wire.ID)
	b = append(b, `,"lease":`...)
	b = appendJSONString(b, wire.Lease)
	if wire.DelayMs != nil {
		b = append(b, `,"delayMs":`...)
		b = strconv.AppendInt(b, *wire.DelayMs, 10)
	}
	if wire.VisibilitySeconds != nil {
		b = append(b, `,"visibilitySeconds":`...)
		b = strconv.AppendInt(b, int64(*wire.VisibilitySeconds), 10)
	}
	if wire.Error != "" {
		b = append(b, `,"error":`...)
		b = appendJSONString(b, wire.Error)
	}
	return append(b, '}')
}

func appendQueueAckBatch(b []byte, messages []AckMessage) []byte {
	b = append(b, `{"messages":`...)
	b = appendLeases(b, messages)
	return append(b, '}')
}

func appendLeases(b []byte, messages []AckMessage) []byte {
	b = append(b, '[')
	for i := range messages {
		if i > 0 {
			b = append(b, ',')
		}
		b = appendQueueAck(b, messages[i].ID, messages[i].Lease)
	}
	return append(b, ']')
}

func decodeFastSentMessage(data []byte, status int) (*SentMessage, error) {
	var out SentMessage
	p := fastJSON{b: data}
	ok := p.membersRaw(func(key []byte) bool {
		switch string(key) {
		case "id":
			s, ok := p.text()
			out.ID = s
			return ok
		case "replaced":
			s, ok := p.text()
			out.Replaced = s
			return ok
		case "duplicate":
			switch p.peek() {
			case 't':
				_, ok := p.literal("true", nil)
				out.Duplicate = true
				return ok
			case 'f':
				_, ok := p.literal("false", nil)
				out.Duplicate = false
				return ok
			}
			return false
		default:
			return p.skip(1)
		}
	}) && p.done()
	if ok {
		return &out, nil
	}
	if err := unmarshalExact(data, &out); err != nil {
		return nil, NewSdkError(KindParse, CodeInvalidJSON, "Failed to parse JSON response: "+err.Error(), status, err)
	}
	return &out, nil
}

func decodeFastSentBatch(data []byte, status int, hint int) ([]SentMessage, error) {
	out := make([]SentMessage, 0, hint)
	found := false
	p := fastJSON{b: data}
	ok := p.membersRaw(func(key []byte) bool {
		if string(key) != "messages" {
			return p.skip(1)
		}
		found = true
		return p.list(func() bool {
			var item SentMessage
			ok := p.membersRaw(func(k []byte) bool {
				switch string(k) {
				case "id":
					s, ok := p.text()
					item.ID = s
					return ok
				case "duplicate":
					switch p.peek() {
					case 't':
						_, ok := p.literal("true", nil)
						item.Duplicate = true
						return ok
					case 'f':
						_, ok := p.literal("false", nil)
						item.Duplicate = false
						return ok
					}
					return false
				default:
					return p.skip(2)
				}
			})
			out = append(out, item)
			return ok
		})
	}) && p.done()
	if ok && found {
		return out, nil
	}
	var wrapper struct {
		Messages []SentMessage `json:"messages"`
	}
	if err := unmarshalExact(data, &wrapper); err != nil {
		return nil, NewSdkError(KindParse, CodeInvalidJSON, "Failed to parse JSON response: "+err.Error(), status, err)
	}
	if wrapper.Messages == nil {
		return nil, parseError(`Expected a JSON object with a "messages" array.`, status, nil)
	}
	return wrapper.Messages, nil
}

func decodeFastReceive(data []byte, status int, hint int) ([]QueueDelivery, error) {
	type span struct {
		start int
		end   int
	}
	var stackSpans [MaxQueueReceiveLimit]span
	spans := stackSpans[:0]
	out := make([]QueueDelivery, 0, hint)
	var lastEnqueued, lastExpires, lastGroup, lastTenant string
	totalBody := 0
	found := false
	p := fastJSON{b: data}
	ok := p.membersRaw(func(key []byte) bool {
		if string(key) != "messages" {
			return p.skip(1)
		}
		found = true
		return p.list(func() bool {
			var d QueueDelivery
			var sp span
			ok := p.membersRaw(func(k []byte) bool {
				switch string(k) {
				case "id":
					s, ok := p.text()
					d.ID = s
					return ok
				case "body":
					start := p.i
					if !p.skip(1) {
						return false
					}
					sp = span{start: start, end: p.i}
					totalBody += sp.end - sp.start
					return true
				case "group":
					if p.peek() == 'n' {
						_, ok := p.literal("null", nil)
						return ok
					}
					s, ok := p.textCached(&lastGroup)
					d.Group = s
					return ok
				case "tenant":
					if p.peek() == 'n' {
						_, ok := p.literal("null", nil)
						return ok
					}
					s, ok := p.textCached(&lastTenant)
					d.Tenant = s
					return ok
				case "attempt":
					start := p.i
					end, integer, ok := p.scanNumber()
					if !ok || !integer {
						return false
					}
					p.i = end
					n, err := strconv.Atoi(string(p.b[start:end]))
					if err != nil {
						return false
					}
					d.Attempt = n
					return true
				case "enqueuedAt":
					s, ok := p.textCached(&lastEnqueued)
					d.EnqueuedAt = s
					return ok
				case "lease":
					s, ok := p.text()
					d.Lease = s
					return ok
				case "expiresAt":
					s, ok := p.textCached(&lastExpires)
					d.ExpiresAt = s
					return ok
				default:
					return p.skip(2)
				}
			})
			out = append(out, d)
			spans = append(spans, sp)
			return ok
		})
	}) && p.done()
	if ok && found {
		if totalBody > 0 {
			slab := make([]byte, totalBody)
			off := 0
			for i := range out {
				sp := spans[i]
				n := copy(slab[off:], data[sp.start:sp.end])
				out[i].Body = json.RawMessage(slab[off : off+n])
				off += n
			}
		}
		return out, nil
	}
	var wrapper struct {
		Messages []QueueDelivery `json:"messages"`
	}
	if err := unmarshalExact(data, &wrapper); err != nil {
		return nil, NewSdkError(KindParse, CodeInvalidJSON, "Failed to parse JSON response: "+err.Error(), status, err)
	}
	if wrapper.Messages == nil {
		return nil, parseError(`Expected a JSON object with a "messages" array.`, status, nil)
	}
	return wrapper.Messages, nil
}

func decodeFastLeaseResult(data []byte, status int) (*LeaseResult, error) {
	var out LeaseResult
	p := fastJSON{b: data}
	ok := p.membersRaw(func(key []byte) bool {
		switch string(key) {
		case "id":
			s, ok := p.text()
			out.ID = s
			return ok
		case "expiresAt":
			if p.peek() == 'n' {
				_, ok := p.literal("null", nil)
				return ok
			}
			s, ok := p.text()
			out.ExpiresAt = s
			return ok
		default:
			return p.skip(1)
		}
	}) && p.done()
	if ok {
		return &out, nil
	}
	if err := unmarshalExact(data, &out); err != nil {
		return nil, NewSdkError(KindParse, CodeInvalidJSON, "Failed to parse JSON response: "+err.Error(), status, err)
	}
	return &out, nil
}

func decodeFastAckBatch(data []byte, status int) (*AckBatchResult, error) {
	out := &AckBatchResult{}
	p := fastJSON{b: data}
	ok := p.membersRaw(func(key []byte) bool {
		switch string(key) {
		case "acknowledged":
			start := p.i
			end, integer, ok := p.scanNumber()
			if !ok || !integer {
				return false
			}
			p.i = end
			n, err := strconv.Atoi(string(p.b[start:end]))
			if err != nil {
				return false
			}
			out.Acknowledged = n
			return true
		case "lost":
			if p.peek() == 'n' {
				_, ok := p.literal("null", nil)
				return ok
			}
			return p.list(func() bool {
				s, ok := p.text()
				out.Lost = append(out.Lost, s)
				return ok
			})
		default:
			return p.skip(1)
		}
	}) && p.done()
	if ok {
		if out.Lost == nil {
			out.Lost = []string{}
		}
		return out, nil
	}
	if err := unmarshalExact(data, out); err != nil {
		return nil, NewSdkError(KindParse, CodeInvalidJSON, "Failed to parse JSON response: "+err.Error(), status, err)
	}
	if out.Lost == nil {
		out.Lost = []string{}
	}
	return out, nil
}
