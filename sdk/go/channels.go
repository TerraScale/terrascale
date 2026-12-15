package terrascale

import (
	"context"
	"encoding/json"
	"net/http"
)

type ChannelStats struct {
	Name        string `json:"name"`
	Subscribers int64  `json:"subscribers"`
	Present     int64  `json:"present"`
	Published   int64  `json:"published"`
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
