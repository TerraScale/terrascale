package main

import (
	"encoding/hex"
	"slices"
	"time"

	ts "github.com/TerraScale/terrascale/sdk/guest-go"
)

const roomName = "wall"

type PaintMessage struct {
	ID       string
	Color    int   `json:"C"`
	Pixels   []int `json:"P"`
	Cursor   int   `json:"X"`
	Sequence int   `json:"N"`
}

type RateWindow struct {
	Window int64
	Events int
}

func (limit *RateWindow) reset(t int64) {
	if t-limit.Window >= 1000 {
		*limit = RateWindow{Window: t}
	}
}

type Session struct {
	ID       string
	Welcomed bool
	RateWindow
}

type Welcome struct {
	Instance *ts.InstanceInfo `json:"instance,omitempty"`
	Visitor  string           `json:"you"`
	Now      int64            `json:"now"`
	Preview  []byte           `json:"preview"`
}
type Cursor struct {
	Visitor  string `json:"id"`
	Position int    `json:"x"`
	Color    int    `json:"c"`
}
type Reply struct {
	Visitor  string  `json:"id,omitempty"`
	Sequence int     `json:"n"`
	Key      string  `json:"key"`
	Stroke   *Stroke `json:"stroke,omitempty"`
	Error    string  `json:"error,omitempty"`
	Database float64 `json:"db,omitempty"`
	App      float64 `json:"app,omitempty"`
}
type Retry struct {
	ID string `json:"retry"`
}
type Departure struct {
	Visitor string `json:"left"`
}

var room = struct {
	preview Board
	limit   RateWindow
}{preview: blank()}

//go:wasmexport on_ws_connect
func connect() int32 {
	return ts.HandleSocketConnect(func(req *ts.Request) *ts.Response {
		if req.Path != "/paint" {
			return ts.Text(404, "Unknown room")
		}
		id, err := ts.Crypto.Random(8)
		if err != nil {
			return ts.Text(503, "Try again")
		}
		return ts.Socket().Room(roomName).State(Session{ID: hex.EncodeToString(id)}).Response()
	})
}

//go:wasmexport on_ws_message
func message() int32 { return ts.HandleSocketMessage(paint) }

func paint(msg *ts.SocketMessage) (*ts.SocketOutput, error) {
	started := time.Now()
	var visitor Session
	if err := msg.DecodeState(&visitor); err != nil {
		return nil, err
	}
	out := ts.NewSocketOutput()
	var input PaintMessage
	if visitor.ID == "" {
		return out, nil
	}
	if err := msg.JSON(&input); err != nil {
		return out, nil
	}
	if input.Cursor < 0 || input.Cursor >= count || input.Color < 0 || input.Color >= 16 {
		return out, nil
	}
	t := now()
	reject := func(reason string) (*ts.SocketOutput, error) {
		return out.SendJSON(msg.Connection, Reply{Error: reason, Sequence: input.Sequence, Key: input.ID})
	}
	if len(input.Pixels) == 0 {
		visitor.reset(t)
		room.limit.reset(t)
		welcome := input.Sequence < 0 && !visitor.Welcomed
		if !welcome && (visitor.Events >= 16 || room.limit.Events >= 600) {
			return out, nil
		}
		visitor.Events++
		room.limit.Events++
		out.WithState(&visitor)
		if welcome {
			visitor.Welcomed = true
			if _, err := out.SendJSON(msg.Connection, Welcome{Instance: msg.Instance, Visitor: visitor.ID, Now: t, Preview: room.preview.Colors}); err != nil {
				return nil, err
			}
		}
		if input.Sequence != 0 {
			input.Cursor = -1
		}
		return out.BroadcastJSON(roomName, Cursor{Visitor: visitor.ID, Position: input.Cursor, Color: input.Color}, false)
	}
	seen := make([]bool, count)
	pixels := input.Pixels[:0]
	for _, pixel := range input.Pixels {
		if pixel < 0 || pixel >= count {
			return reject("Outside the wall")
		}
		if !seen[pixel] {
			seen[pixel] = true
			pixels = append(pixels, pixel)
		}
	}
	stroke := Stroke{Key: strokeKey(input.ID, t), Color: input.Color, Pixels: pixels}
	if stroke.Key == "" {
		return reject("Invalid or expired stroke ID.")
	}
	ack := Reply{Visitor: visitor.ID, Sequence: input.Sequence, Key: input.ID, Stroke: &stroke}
	saving := time.Now()
	_, err := strokes.InsertWithID(input.ID, stroke)
	ack.Database = millis(time.Since(saving))
	if err != nil {
		if !ts.IsConflict(err) {
			return out.SendJSON(msg.Connection, Retry{ID: input.ID})
		}
		existing, err := strokes.Get(input.ID, nil)
		if err != nil || existing == nil {
			return out.SendJSON(msg.Connection, Retry{ID: input.ID})
		}
		saved := existing.Data
		if saved.Key != stroke.Key || saved.Color != stroke.Color || !slices.Equal(saved.Pixels, stroke.Pixels) {
			return reject("Stroke ID already used.")
		}
		return out.SendJSON(msg.Connection, ack)
	}
	room.preview.paint(stroke)
	ack.App = millis(time.Since(started)) - ack.Database
	return out.BroadcastJSON(roomName, ack, false)
}

//go:wasmexport on_ws_close
func closeRoom() int32 {
	return ts.HandleSocketClose(func(event *ts.SocketClose) (*ts.SocketOutput, error) {
		var visitor Session
		if err := event.DecodeState(&visitor); err != nil {
			return nil, err
		}
		return ts.NewSocketOutput().BroadcastJSON(roomName, Departure{Visitor: visitor.ID}, true)
	})
}
