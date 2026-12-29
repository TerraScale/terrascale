package main

import (
	_ "embed"
	"encoding/hex"
	"encoding/json"
	ts "github.com/TerraScale/terrascale/sdk/guest-go"
	"strconv"
	"strings"
	"time"
)

func main() {}

//go:embed index.html
var page string

type Stroke struct {
	K string
	C int
	P []int
}

type Input struct {
	ID string
	C  int
	P  []int
	X  int
	N  int
}

type Session struct {
	ID            string
	Welcomed      bool
	Window        int64
	Cells, Events int
}

const count = 128 * 80
const budget = 96

var strokes = ts.CollectionOf[Stroke]("strokes")
var snapshots = ts.CollectionOf[Board]("snapshots")

type Board struct {
	Scene  string
	Colors []byte
	Keys   []string
}

func blank() Board { return Board{Colors: make([]byte, count), Keys: make([]string, count)} }
func (b Board) paint(s Stroke) {
	for _, p := range s.P {
		if b.Keys[p] < s.K {
			b.Keys[p] = s.K
			b.Colors[p] = byte(s.C)
		}
	}
}

var cache = blank()
var total Session

func key(t int64) string  { return strconv.FormatInt(t, 10) }
func now() int64          { return time.Now().UnixMilli() }
func encode(v any) string { b, _ := json.Marshal(v); return string(b) }
func (s *Session) reset(t int64) {
	if t-s.Window >= 1000 {
		s.Window = t
		s.Cells = 0
		s.Events = 0
	}
}

//go:wasmexport handle
func handle() int32 {
	return ts.DispatchHandle(func(r *ts.Request) *ts.Response {
		switch strings.TrimPrefix(r.Path, "/wall") {
		case "", "/":
			return ts.HTML(200, page)
		case "/history":
			q := strokes.Query().Sort("K", ts.Asc).Limit(200)
			if from := r.QueryParam("from"); from != "" {
				if _, e := strconv.ParseInt(from, 10, 64); e != nil || len(from) != 13 {
					return ts.Text(400, "Invalid time")
				}
				q = q.Where(ts.Gte("K", from))
			}
			p, e := q.Cursor(r.QueryParam("cursor")).Run()
			if e != nil {
				return ts.Text(503, "History unavailable")
			}
			data := make([]Stroke, len(p.Items))
			for i, d := range p.Items {
				data[i] = d.Data
			}
			return ts.JSON(200, map[string]any{"items": data, "next": p.NextCursor, "now": now()})
		case "/base":
			b, e := initial()
			if e != nil {
				return ts.Text(503, "Snapshot unavailable")
			}
			return ts.JSON(200, map[string]any{"colors": b.Colors, "scene": b.Scene, "now": now()})
		}
		return ts.Text(404, "Unknown path")
	})
}

//go:wasmexport on_ws_connect
func connect() int32 {
	return ts.HandleSocketConnect(func(r *ts.Request) *ts.Response {
		if strings.TrimPrefix(r.Path, "/wall") != "/paint" {
			return ts.Text(404, "Unknown room")
		}
		id, e := ts.Crypto.Random(8)
		if e != nil {
			return ts.Text(503, "Try again")
		}
		return ts.Socket().Room("wall").State(Session{ID: hex.EncodeToString(id)}).Response()
	})
}

//go:wasmexport on_ws_message
func message() int32 {
	return ts.HandleSocketMessage(func(m *ts.SocketMessage) (*ts.SocketOutput, error) {
		o := ts.NewSocketOutput()
		var s Session
		var in Input
		if m.DecodeState(&s) != nil || s.ID == "" || len(m.Body) > 1024 || json.Unmarshal(m.Body, &in) != nil || in.X < 0 || in.X >= count || in.C < 0 || in.C >= 16 {
			return o, nil
		}
		t := now()
		s.reset(t)
		total.reset(t)
		o.State = &s
		reply := func(msg string) (*ts.SocketOutput, error) {
			return o.Send(m.Connection, encode(map[string]any{"error": msg, "n": in.N, "key": in.ID})), nil
		}
		if s.Events >= 16 || total.Events >= 600 || s.Cells+len(in.P) > budget || total.Cells+len(in.P) > 8192 {
			return reply("Paint limit reached. Try again in a second.")
		}
		s.Events++
		total.Events++
		if len(in.P) == 0 {
			if in.N < 0 && !s.Welcomed {
				s.Welcomed = true
				o.Send(m.Connection, encode(map[string]any{"you": s.ID, "now": t, "preview": cache.Colors}))
			}
			if in.N != 0 {
				in.X = -1
			}
			return o.Broadcast("wall", encode(map[string]any{"id": s.ID, "x": in.X, "c": in.C}), false), nil
		}
		for _, p := range in.P {
			if p < 0 || p >= count {
				return reply("Outside the wall")
			}
		}
		s.Cells += len(in.P)
		total.Cells += len(in.P)
		k := strokeKey(in.ID, t)
		if k == "" {
			return reply("Invalid or expired stroke ID.")
		}
		a := Stroke{k, in.C, in.P}
		if _, e := strokes.InsertWithID(in.ID, a); e != nil {
			doc, err := strokes.Get(in.ID, nil)
			if err != nil || doc == nil {
				return o.Send(m.Connection, encode(map[string]any{"retry": in.ID})), nil
			}
			if encode(doc.Data) != encode(a) {
				return reply("Stroke ID already used.")
			}
			return o.Send(m.Connection, encode(map[string]any{"id": s.ID, "n": in.N, "key": in.ID, "stroke": doc.Data})), nil
		}
		cache.paint(a)
		return o.Broadcast("wall", encode(map[string]any{"id": s.ID, "n": in.N, "key": in.ID, "stroke": a}), false), nil
	})
}

//go:wasmexport on_ws_close
func closeRoom() int32 {
	return ts.HandleSocketClose(func(m *ts.SocketClose) (*ts.SocketOutput, error) {
		var s Session
		if e := m.DecodeState(&s); e != nil {
			return nil, e
		}
		return ts.NewSocketOutput().Broadcast("wall", encode(map[string]string{"left": s.ID}), true), nil
	})
}

//go:wasmexport on_cron
func compact() int32 {
	return ts.HandleCron(func(*ts.CronEvent) error {
		cutoff := key(now() - 86400000)
		d, e := snapshots.Query().First()
		if e != nil {
			return e
		}
		b := blank()
		if d != nil {
			b = d.Data
		}
		for i := 0; i < 8; i++ {
			p, e := strokes.Query().Where(ts.Lt("K", cutoff)).Limit(90).Run()
			if e != nil || len(p.Items) == 0 {
				return e
			}
			ops := []ts.TransactionOp{}
			for _, v := range p.Items {
				b.paint(v.Data)
				ops = append(ops, ts.TransactionOp{Op: ts.TxDelete, Collection: "strokes", ID: v.ID})
			}
			ops = append(ops, ts.TransactionOp{Op: ts.TxUpsert, Collection: "snapshots", ID: snapshotID, Data: b})
			if _, e = ts.MainDB().Transaction(ops, false); e != nil {
				return e
			}
		}
		return nil
	})
}
