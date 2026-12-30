package main

import (
	_ "embed"
	"strconv"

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
	r.Get("/history", history)
	r.Get("/base", base)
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

func history(req *ts.Request) *ts.Response {
	query := strokes.Query().Sort("K", ts.Asc).Limit(200)
	if from := req.QueryParam("from"); from != "" {
		if _, err := strconv.ParseInt(from, 10, 64); err != nil || len(from) != 13 {
			return ts.Text(400, "Invalid time")
		}
		query = query.Where(ts.Gte("K", from))
	}
	result, err := query.Cursor(req.QueryParam("cursor")).Run()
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
	board, err := initial()
	if err != nil {
		return ts.Text(503, "Snapshot unavailable")
	}
	return ts.JSON(200, BaseResponse{Colors: board.Colors, Scene: board.Scene, Now: now()})
}
