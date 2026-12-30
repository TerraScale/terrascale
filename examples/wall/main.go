package main

import (
	_ "embed"
	"strconv"
	"time"

	ts "github.com/TerraScale/terrascale/sdk/guest-go"
)

func main() {}

//go:embed index.html
var page string

var router = buildRouter()

func buildRouter() *ts.Router {
	r := ts.NewRouter()
	ts.Telemetry.TraceDatabase(true)
	studioRoutes(r)
	r.Get("/", func(*ts.Request) *ts.Response { return ts.HTML(200, page).CachePublic(60, "wall") })
	r.Get("/history", timed(history))
	r.Get("/base", timed(base))
	r.NotFound(func(*ts.Request) *ts.Response { return ts.Text(404, "Unknown path") })
	return r
}

//go:wasmexport handle
func handle() int32 { return ts.HandleRequest(router) }

type HistoryResponse struct {
	Items []Stroke `json:"items"`
	Next  string   `json:"next"`
	Now   int64    `json:"now"`
}

type BaseResponse struct {
	Colors []byte `json:"colors"`
	Scene  string `json:"scene"`
	Now    int64  `json:"now"`
}

var databaseTime time.Duration

func millis(d time.Duration) float64 { return float64(d.Microseconds()) / 1000 }

func timed(next func(*ts.Request) *ts.Response) func(*ts.Request) *ts.Response {
	return func(req *ts.Request) *ts.Response {
		databaseTime = 0
		start := time.Now()
		answer := next(req)
		format := func(d time.Duration) string { return strconv.FormatFloat(millis(d), 'f', 2, 64) }
		return answer.SetHeader("Server-Timing", "db;dur="+format(databaseTime)+", app;dur="+format(time.Since(start)-databaseTime))
	}
}

func readPage(query func(limit int) (*ts.Page[Stroke], error)) (*ts.Page[Stroke], error) {
	start := time.Now()
	defer func() { databaseTime += time.Since(start) }()
	for limit := 120; ; limit /= 4 {
		page, err := query(limit)
		if err == nil || limit < 8 || ts.ErrorCode(err) != ts.CodeLimitExceeded {
			return page, err
		}
	}
}

func history(req *ts.Request) *ts.Response {
	query := strokes.Query().Sort("K", ts.Asc)
	if from := req.QueryParam("from"); from != "" {
		if _, err := strconv.ParseInt(from, 10, 64); err != nil || len(from) != 13 {
			return ts.Text(400, "Invalid time")
		}
		query = query.Where(ts.Gte("K", from))
	}
	result, err := readPage(func(limit int) (*ts.Page[Stroke], error) {
		return query.Limit(limit).Cursor(req.QueryParam("cursor")).Run()
	})
	if err != nil {
		return ts.Text(503, "History unavailable")
	}
	items := make([]Stroke, len(result.Items))
	for i, doc := range result.Items {
		items[i] = doc.Data
	}
	return ts.JSON(200, HistoryResponse{Items: items, Next: result.NextCursor, Now: now()})
}

func base(*ts.Request) *ts.Response {
	start := time.Now()
	var board Board
	doc, err := snapshots.Query().Select("Scene", "Colors").First()
	if err == nil && doc != nil {
		board = doc.Data
	} else if err == nil {
		board, err = initial()
	}
	databaseTime = time.Since(start)
	if err != nil {
		return ts.Text(503, "Snapshot unavailable")
	}
	return ts.JSON(200, BaseResponse{Colors: board.Colors, Scene: board.Scene, Now: now()})
}
