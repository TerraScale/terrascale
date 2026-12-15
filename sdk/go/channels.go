package terrascale

import (
	"bytes"
	"context"
	"encoding/json"
	"net/http"
	"reflect"
	"strconv"
)

type ChannelStats struct {
	Name        string `json:"name"`
	Subscribers int64  `json:"subscribers"`
	Present     int64  `json:"present"`
	Published   int64  `json:"published"`
}

type ChannelBroadcast struct {
	Event string
	Data  any
}

type ChannelEventOp string

const (
	ChannelOpSubscribed   ChannelEventOp = "subscribed"
	ChannelOpUnsubscribed ChannelEventOp = "unsubscribed"
	ChannelOpBroadcast    ChannelEventOp = "broadcast"
	ChannelOpPresence     ChannelEventOp = "presence"
	ChannelOpError        ChannelEventOp = "error"
)

type ChannelEvent struct {
	Op      ChannelEventOp  `json:"op"`
	Channel string          `json:"channel"`
	Event   string          `json:"event,omitempty"`
	Data    json.RawMessage `json:"data,omitempty"`
	Code    string          `json:"code,omitempty"`
	Message string          `json:"message,omitempty"`
}

func (e *ChannelEvent) Decode(out any) error {
	if len(e.Data) == 0 {
		return parseError("Channel event has no data.", 0, nil)
	}
	switch dst := out.(type) {
	case *any:
		if dst != nil {
			if v, ok := decodeJSONAny(e.Data); ok {
				*dst = v
				return nil
			}
		}
	case *Document:
		if dst != nil && *dst == nil {
			if v, ok := decodeJSONAny(e.Data); ok {
				if v == nil {
					*dst = nil
					return nil
				}
				if m, isMap := v.(map[string]any); isMap {
					*dst = m
					return nil
				}
			}
		}
	default:
		if rv := reflect.ValueOf(out); rv.Kind() == reflect.Pointer && !rv.IsNil() && rv.Elem().Kind() == reflect.Struct && rv.Elem().IsZero() {
			if plan := fdPlanFor(rv.Type().Elem()); plan != nil {
				p := fastJSON{b: e.Data}
				if plan.decode(&p, rv.Elem(), 1) && p.done() {
					return nil
				}
				rv.Elem().SetZero()
			}
		}
	}
	if err := unmarshalExact(e.Data, out); err != nil {
		return parseError("Failed to decode channel event data: "+err.Error(), 0, err)
	}
	return nil
}

func (e *ChannelEvent) Presence() ([]PresenceMember, error) {
	var members []PresenceMember
	if len(e.Data) == 0 {
		return members, nil
	}
	if err := e.Decode(&members); err != nil {
		return nil, err
	}
	return members, nil
}

func (e *ChannelEvent) Err() error {
	if e.Op != ChannelOpError {
		return nil
	}
	code := e.Code
	if code == "" {
		code = CodeInternalError
	}
	message := e.Message
	if message == "" {
		message = "Channel request failed."
	}
	return NewSdkError(KindHTTP, code, message, 0, nil)
}

type PresenceMember struct {
	ID   string          `json:"id"`
	Data json.RawMessage `json:"data,omitempty"`
}

func (m *PresenceMember) Decode(out any) error {
	if err := unmarshalExact(m.Data, out); err != nil {
		return parseError("Failed to decode presence data: "+err.Error(), 0, err)
	}
	return nil
}

type channelFrame struct {
	Op      string          `json:"op"`
	Channel string          `json:"channel"`
	Event   string          `json:"event,omitempty"`
	Data    json.RawMessage `json:"data,omitempty"`
}

type channelEventCache struct {
	channel string
	event   string
}

var channelEventKeys = [...]string{"op", "channel", "event", "data", "code", "message"}

func unmarshalChannelEvent(raw []byte, cache *channelEventCache) (ChannelEvent, bool) {
	var ev ChannelEvent
	if decodeChannelEvent(raw, &ev, cache) {
		return ev, true
	}
	ev = ChannelEvent{}
	return ev, json.Unmarshal(raw, &ev) == nil
}

func decodeChannelEvent(raw []byte, out *ChannelEvent, cache *channelEventCache) bool {
	if cache == nil {
		cache = new(channelEventCache)
	}
	p := fastJSON{b: raw}
	var seen uint8
	ok := p.membersRaw(func(key []byte) bool {
		idx := channelEventKeyIndex(key)
		if idx < 0 {
			if _, known := knownJSONKeyBytes(key, channelEventKeys[:]...); !known {
				return false
			}
			return p.skip(1)
		}
		bit := uint8(1) << idx
		if seen&bit != 0 {
			return false
		}
		seen |= bit
		switch idx {
		case 0:
			return decodeChannelOp(&p, &out.Op)
		case 1:
			if p.peek() == 'n' {
				_, ok := p.literal("null", nil)
				return ok
			}
			s, ok := p.textCached(&cache.channel)
			out.Channel = s
			return ok
		case 2:
			if p.peek() == 'n' {
				_, ok := p.literal("null", nil)
				return ok
			}
			s, ok := p.textCached(&cache.event)
			out.Event = s
			return ok
		case 3:
			start := p.i
			if !p.skip(1) {
				return false
			}
			out.Data = append([]byte(nil), raw[start:p.i]...)
			return true
		case 4:
			if p.peek() == 'n' {
				_, ok := p.literal("null", nil)
				return ok
			}
			s, ok := p.text()
			out.Code = s
			return ok
		case 5:
			if p.peek() == 'n' {
				_, ok := p.literal("null", nil)
				return ok
			}
			s, ok := p.text()
			out.Message = s
			return ok
		}
		return false
	})
	return ok && p.done()
}

func channelEventKeyIndex(key []byte) int {
	switch string(key) {
	case "op":
		return 0
	case "channel":
		return 1
	case "event":
		return 2
	case "data":
		return 3
	case "code":
		return 4
	case "message":
		return 5
	}
	return -1
}

func decodeChannelOp(p *fastJSON, dst *ChannelEventOp) bool {
	c := p.peek()
	if c == 'n' {
		_, ok := p.literal("null", nil)
		return ok
	}
	if c != '"' {
		return false
	}
	start := p.i + 1
	for j := start; j < len(p.b); j++ {
		b := p.b[j]
		if b == '"' {
			p.i = j + 1
			switch string(p.b[start:j]) {
			case string(ChannelOpBroadcast):
				*dst = ChannelOpBroadcast
			case string(ChannelOpSubscribed):
				*dst = ChannelOpSubscribed
			case string(ChannelOpUnsubscribed):
				*dst = ChannelOpUnsubscribed
			case string(ChannelOpPresence):
				*dst = ChannelOpPresence
			case string(ChannelOpError):
				*dst = ChannelOpError
			default:
				*dst = ChannelEventOp(p.b[start:j])
			}
			return true
		}
		if b == '\\' || b < 0x20 || b >= 0x80 {
			break
		}
	}
	s, ok := p.str()
	*dst = ChannelEventOp(s)
	return ok
}

func channelBroadcastPrefix(channel string) []byte {
	b := make([]byte, 0, len(channel)+38)
	b = append(b, `{"op":"broadcast","channel":`...)
	b = appendJSONString(b, channel)
	b = append(b, `,"event":`...)
	return b
}

func isValidFastJSON(raw []byte) bool {
	p := fastJSON{b: raw}
	p.space()
	return p.skip(1) && p.done()
}

func encodeBroadcastPayload(buf *bytes.Buffer, enc **json.Encoder, prefix []byte, event string, data any) error {
	buf.Reset()
	b := buf.AvailableBuffer()
	b = append(b, prefix...)
	b = appendJSONString(b, event)
	if raw, ok := data.(json.RawMessage); ok {
		if len(raw) > 0 {
			b = append(b, `,"data":`...)
			if isValidFastJSON(raw) {
				b = append(b, raw...)
				b = append(b, '}')
				buf.Write(b)
				return nil
			}
			buf.Write(b)
			if err := json.Compact(buf, raw); err != nil {
				return invalidDocumentError("Channel message could not be encoded as JSON: " + err.Error())
			}
			buf.WriteByte('}')
			return nil
		}
		b = append(b, '}')
		buf.Write(b)
		return nil
	}
	b = append(b, `,"data":`...)
	b, handled, err := appendChannelScalar(b, data)
	if err != nil {
		return invalidDocumentError("Broadcast data could not be encoded as JSON: " + err.Error())
	}
	if handled {
		b = append(b, '}')
		buf.Write(b)
		return nil
	}
	buf.Write(b)
	var e *json.Encoder
	if enc != nil {
		if *enc == nil {
			*enc = json.NewEncoder(buf)
			(*enc).SetEscapeHTML(false)
		}
		e = *enc
	} else {
		e = json.NewEncoder(buf)
		e.SetEscapeHTML(false)
	}
	if err := e.Encode(data); err != nil {
		return invalidDocumentError("Broadcast data could not be encoded as JSON: " + err.Error())
	}
	out := buf.Bytes()
	if n := len(out); n > 0 && out[n-1] == '\n' {
		buf.Truncate(n - 1)
	}
	buf.WriteByte('}')
	return nil
}

func appendChannelScalar(b []byte, v any) ([]byte, bool, error) {
	switch x := v.(type) {
	case nil:
		return append(b, "null"...), true, nil
	case string:
		return appendJSONString(b, x), true, nil
	case bool:
		return strconv.AppendBool(b, x), true, nil
	case int:
		return strconv.AppendInt(b, int64(x), 10), true, nil
	case int8:
		return strconv.AppendInt(b, int64(x), 10), true, nil
	case int16:
		return strconv.AppendInt(b, int64(x), 10), true, nil
	case int32:
		return strconv.AppendInt(b, int64(x), 10), true, nil
	case int64:
		return strconv.AppendInt(b, x, 10), true, nil
	case uint:
		return strconv.AppendUint(b, uint64(x), 10), true, nil
	case uint8:
		return strconv.AppendUint(b, uint64(x), 10), true, nil
	case uint16:
		return strconv.AppendUint(b, uint64(x), 10), true, nil
	case uint32:
		return strconv.AppendUint(b, uint64(x), 10), true, nil
	case uint64:
		return strconv.AppendUint(b, x, 10), true, nil
	case float32:
		out, err := appendJSONFloat(b, float64(x), 32)
		return out, true, err
	case float64:
		out, err := appendJSONFloat(b, x, 64)
		return out, true, err
	}
	return b, false, nil
}

func encodeChannelFrame(buf *bytes.Buffer, frame channelFrame) error {
	buf.Reset()
	b := buf.AvailableBuffer()
	b = append(b, `{"op":`...)
	b = appendJSONString(b, frame.Op)
	b = append(b, `,"channel":`...)
	b = appendJSONString(b, frame.Channel)
	if frame.Event != "" {
		b = append(b, `,"event":`...)
		b = appendJSONString(b, frame.Event)
	}
	if len(frame.Data) > 0 {
		b = append(b, `,"data":`...)
		if isValidFastJSON(frame.Data) {
			b = append(b, frame.Data...)
			b = append(b, '}')
			buf.Write(b)
			return nil
		}
		buf.Write(b)
		if err := json.Compact(buf, frame.Data); err != nil {
			return invalidDocumentError("Channel message could not be encoded as JSON: " + err.Error())
		}
		buf.WriteByte('}')
		return nil
	}
	b = append(b, '}')
	buf.Write(b)
	return nil
}

func (db *Database) ListChannels(ctx context.Context) ([]ChannelStats, error) {
	path, err := db.path("channels")
	if err != nil {
		return nil, err
	}
	items, _, err := fetchArrayField[ChannelStats](ctx, db.t, &call{method: http.MethodGet, path: path}, "channels", "a")
	return items, err
}

func (db *Database) Broadcast(ctx context.Context, channel, event string, data any) error {
	if err := checkResourceName("Channel", channel); err != nil {
		return err
	}
	if event == "" {
		return validationError("Broadcast requires an event name.")
	}
	path, err := db.path("channels", channel, "broadcast")
	if err != nil {
		return err
	}
	raw, err := marshalJSON(data)
	if err != nil {
		return invalidDocumentError("Broadcast data could not be encoded as JSON: " + err.Error())
	}
	body := struct {
		Event string          `json:"event"`
		Data  json.RawMessage `json:"data"`
	}{Event: event, Data: raw}
	var out struct {
		Published bool `json:"published"`
	}
	return db.t.do(ctx, &call{method: http.MethodPost, path: path, json: &body}, &out)
}
