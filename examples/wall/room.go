package main

import (
	"encoding/hex"
	"slices"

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
	Window        int64
	Cells, Events int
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
	var visitor Session
	if err := msg.DecodeState(&visitor); err != nil {
		return nil, err
	}
	out := ts.NewSocketOutput()
	var input PaintMessage
	if visitor.ID == "" || len(msg.Body) > 1024 {
		return out, nil
	}
	if err := msg.JSON(&input); err != nil {
		return out, nil
	}
	if input.Cursor < 0 || input.Cursor >= count || input.Color < 0 || input.Color >= 16 {
		return out, nil
	}
	t := now()
	visitor.reset(t)
	room.limit.reset(t)
	out.WithState(&visitor)
	reject := func(reason string) (*ts.SocketOutput, error) {
		return out.SendJSON(msg.Connection, Reply{Error: reason, Sequence: input.Sequence, Key: input.ID})
	}
	cells := len(input.Pixels)
	if visitor.Events >= 16 || room.limit.Events >= 600 || visitor.Cells+cells > budget || room.limit.Cells+cells > 8192 {
		return reject("Paint limit reached. Try again in a second.")
	}
	visitor.Events++
	room.limit.Events++
	if cells == 0 {
		if input.Sequence < 0 && !visitor.Welcomed {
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
	for _, pixel := range input.Pixels {
		if pixel < 0 || pixel >= count {
			return reject("Outside the wall")
		}
	}
	visitor.Cells += cells
	room.limit.Cells += cells
	stroke := Stroke{Key: strokeKey(input.ID, t), Color: input.Color, Pixels: input.Pixels}
	if stroke.Key == "" {
		return reject("Invalid or expired stroke ID.")
	}
	ack := Reply{Visitor: visitor.ID, Sequence: input.Sequence, Key: input.ID, Stroke: &stroke}
	if _, err := strokes.InsertWithID(input.ID, stroke); err != nil {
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
