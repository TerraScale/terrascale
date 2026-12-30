package main

import (
	"strconv"
	"strings"
	"time"

	ts "github.com/TerraScale/terrascale/sdk/guest-go"
)

const (
	count      = 128 * 80
	budget     = 96
	snapshotID = "00000000000000000000000001"
)

type Stroke struct {
	Key    string `json:"K"`
	Color  int    `json:"C"`
	Pixels []int  `json:"P"`
}
type Board struct {
	Scene  string
	Colors []byte
	Keys   []string
}

var strokes = ts.CollectionOf[Stroke]("strokes")
var snapshots = ts.CollectionOf[Board]("snapshots")

func key(t int64) string { return strconv.FormatInt(t, 10) }
func now() int64         { return time.Now().UnixMilli() }
func blank() Board       { return Board{Colors: make([]byte, count), Keys: make([]string, count)} }
func (b Board) paint(stroke Stroke) {
	for _, pixel := range stroke.Pixels {
		if b.Keys[pixel] < stroke.Key {
			b.Keys[pixel] = stroke.Key
			b.Colors[pixel] = byte(stroke.Color)
		}
	}
}

func initial() (Board, error) {
	doc, err := snapshots.Query().First()
	if err != nil {
		return Board{}, err
	}
	if doc != nil {
		return doc.Data, nil
	}
	board := blank()
	prior, err := strokes.Query().First()
	if err != nil || prior != nil {
		return board, err
	}
	board.Scene = key(now())
	landscape(board.Colors)
	if _, err = snapshots.InsertWithID(snapshotID, board); err == nil {
		return board, nil
	}
	if !ts.IsConflict(err) {
		return Board{}, err
	}
	winner, readErr := snapshots.Get(snapshotID, nil)
	if readErr != nil {
		return Board{}, readErr
	}
	if winner == nil {
		return Board{}, err
	}
	return winner.Data, nil
}

func strokeKey(id string, t int64) string {
	if len(id) != 26 {
		return ""
	}
	var ms int64
	for i := 0; i < len(id); i++ {
		v := strings.IndexByte("0123456789ABCDEFGHJKMNPQRSTVWXYZ", id[i])
		if v < 0 {
			return ""
		}
		if i < 10 {
			ms = ms*32 + int64(v)
		}
	}
	if ms < t-86400000 || ms > t+5000 {
		return ""
	}
	return key(ms) + id[10:]
}
