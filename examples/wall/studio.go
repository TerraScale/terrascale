package main

import (
	"encoding/hex"
	"strconv"
	"strings"

	ts "github.com/TerraScale/terrascale/sdk/guest-go"
)

const lifetime = 900000
const cookieName = "wallVisit"

var actions = ts.CollectionOf[Action]("actions")
var areas = ts.CollectionOf[Area]("areas")
var gallery = ts.CollectionOf[Bookmark]("bookmarks")

type Action struct {
	Visitor string
	When    int64
}
type Area struct {
	Title     string
	Pixels    string
	Histogram []float64
	Batch     string
	Published bool
	Expires   int64
}
type Bookmark struct {
	Owner   string
	Area    string
	Expires int64
}
type Report struct {
	Results  map[string]string
	Items    []Area
	Account  string
	Download string
	Ticket   string
	Receipt  string
	Accent   bool
}

func newReport() Report   { return Report{Results: make(map[string]string)} }
func number(n int) string { return strconv.Itoa(n) }
func failure(err error) *ts.Response {
	ts.Telemetry.CaptureError(err)
	return ts.Text(ts.HTTPStatusForError(err), "Studio unavailable. "+ts.ErrorCode(err))
}

func studioRoutes(r *ts.Router) {
	r.Post("/studio", studio)
	r.Post("/save", ts.RequireUser(save))
	r.Post("/stencil", ts.RequireUser(stencil))
	r.Get("/print/{id}", download)
	r.Get("/edition", edition)
	r.Get("/stream", stream)
	r.Get("/feed", feed)
}

func allow(visitor string) error {
	t := now()
	recent := ts.Gt("When", t-60000)
	for _, check := range []struct {
		filter ts.Filter
		max    int
	}{{recent, 300}, {ts.And(recent, ts.Eq("Visitor", visitor)), 30}} {
		page, err := actions.Query().Where(check.filter).Limit(1).IncludeTotal(true).Run()
		if err != nil {
			return err
		}
		if page.Total == nil || *page.Total >= int64(check.max) {
			return &ts.Error{Code: ts.CodeLimitExceeded, Message: "Studio limit reached"}
		}
	}
	_, err := actions.Insert(Action{Visitor: visitor, When: t})
	return err
}

func studio(req *ts.Request) *ts.Response {
	if len(req.Body) > 2048 || req.HeaderGet("X-Wall") != "studio" {
		return ts.Text(400, "Use the wall studio.")
	}
	visitor := req.CookieValue(cookieName)
	if len(visitor) != 32 {
		nonce, err := ts.Crypto.Random(16)
		if err != nil {
			return failure(err)
		}
		visitor = hex.EncodeToString(nonce)
	}
	if err := allow(visitor); err != nil {
		return failure(err)
	}
	result := newReport()
	var err error
	switch req.FormValue("action") {
	case "open":
		err = overview(req, &result)
	case "index":
		err = indexTiles(req, &result)
	case "search":
		err = searchTiles(req, &result)
	case "export":
		err = requestPrint(req, visitor, &result)
	case "check":
		err = checkPrint(req, visitor, &result)
	case "delete":
		err = removePrint(req, visitor, &result)
	case "proof", "reject":
		err = review(visitor, req.FormValue("action") == "reject", &result)
	case "tools":
		err = discovery(&result)
	case "fetch":
		err = inspiration(&result)
	case "break":
		err = brokenLink(&result)
	default:
		return ts.Text(400, "Unknown studio action")
	}
	if err != nil {
		return failure(err)
	}
	ttl := 900
	private := true
	return ts.JSON(200, result).SetCookie(ts.Cookie{Name: cookieName, Value: visitor, Path: "/wall", HTTPOnly: &private, MaxAge: &ttl, SameSite: "Lax"})
}

func overview(req *ts.Request, result *Report) error {
	session, err := ts.Auth.Session()
	if err != nil {
		return err
	}
	flag, err := ts.Auth.Feature("wall_highlights")
	if err != nil {
		return err
	}
	result.Accent = flag.Enabled
	result.Account = ts.SignInURL("/wall")
	state := "Guest"
	if session.User != nil {
		state = "Signed in"
		result.Account = ts.SignOutURL("/wall")
		saved, err := gallery.Query().Where(ts.And(ts.Eq("Owner", session.User.ID), ts.Gt("Expires", now()))).Limit(20).Run()
		if err != nil {
			return err
		}
		state += " · " + number(len(saved.Items)) + " saved"
		for _, doc := range saved.Items {
			result.Items = append(result.Items, Area{Title: "Saved area", Pixels: doc.Data.Area})
		}
	}
	result.Results["Auth"] = state + " · highlights " + strconv.FormatBool(flag.Enabled)
	result.Results["Account links"] = result.Account
	result.Results["Tenancy"] = "Shared wall"
	if session.Tenant != nil {
		result.Results["Tenancy"] = "Tenant session"
	}
	result.Results["HTTP routes"] = req.Method + " " + req.Mount + req.Path
	result.Results["Cookies and forms"] = req.FormValue("action") + " · " + strconv.FormatBool(req.CookieValue(cookieName) != "")
	result.Results["Uploads"] = "Sign in for a private stencil"
	if session.User != nil {
		result.Results["Uploads"] = "Ready for a text stencil"
	}
	return readMaintenance(result)
}

func tile(title, pixels, batch string) (Area, error) {
	if len(pixels) != 160 {
		return Area{}, &ts.Error{Code: ts.CodeInvalidRequest, Message: "Choose a 16 by 10 tile"}
	}
	hist := make([]float64, 16)
	for i := range pixels {
		value := strings.IndexByte("0123456789abcdef", pixels[i])
		if value < 0 {
			return Area{}, &ts.Error{Code: ts.CodeInvalidRequest, Message: "Unknown colour"}
		}
		hist[value]++
	}
	return Area{Title: title, Pixels: pixels, Histogram: hist, Batch: batch, Expires: now() + lifetime}, nil
}

func indexTiles(req *ts.Request, result *Report) error {
	batch := req.ID
	tiles := make([]Area, 3)
	for i, title := range []string{"Sky", "Lake", "Forest"} {
		area, err := tile(title, req.FormValue("tile"+number(i)), batch)
		if err != nil {
			return err
		}
		tiles[i] = area
	}
	bulk, err := areas.BulkInsert(tiles)
	if err != nil {
		return err
	}
	if len(bulk.IDs) != len(tiles) {
		return &ts.Error{Code: ts.CodeInternal, Message: "Incomplete tile batch"}
	}
	updated, err := areas.BulkUpdate(ts.Eq("Batch", batch), ts.Patch{"Published": true})
	if err != nil {
		return err
	}
	result.Results["Bulk"] = number(len(bulk.IDs)) + " added · " + number(updated) + " published"
	docs, err := areas.GetMany(bulk.IDs, nil)
	if err != nil {
		return err
	}
	if len(docs) == 0 || docs[0] == nil {
		return &ts.Error{Code: ts.CodeNotFound, Message: "Tile missing"}
	}
	doc := docs[0]
	if _, err = areas.Update(doc.ID, ts.Patch{"Title": "Night sky"}, &ts.UpdateOptions{ExpectedUpdatedAt: doc.UpdatedAt}); err != nil {
		return err
	}
	result.Results["Optimistic concurrency"] = "Updated " + doc.Data.Title + " at " + doc.UpdatedAt
	result.Results["Read"] = number(len(docs)) + " tiles read"
	result.Results["Write"] = "Published " + number(updated) + " tiles"
	ops := make([]ts.TransactionOp, 0, 2)
	for _, item := range docs[1:] {
		if item == nil {
			return &ts.Error{Code: ts.CodeNotFound, Message: "Tile missing"}
		}
		framed := item.Data
		framed.Title += " reflection"
		ops = append(ops, areas.UpsertOp(item.ID, framed))
	}
	if _, err = ts.MainDB().Transaction(ops, false); err != nil {
		return err
	}
	result.Results["Transactions"] = number(len(ops)) + " titles committed"
	for page, err := range areas.Query().WhereEq("Batch", batch).Limit(2).Pages() {
		if err != nil {
			return err
		}
		for _, item := range page.Items {
			result.Items = append(result.Items, item.Data)
		}
	}
	result.Results["Filter and cursor"] = number(len(result.Items)) + " tiles · page size 2"
	purge, err := ts.Realtime.PurgeCache([]string{"palette"}, nil)
	if err != nil {
		return err
	}
	result.Results["Page cache"] = purge.Delivered + " · " + number(purge.Purged) + " purged"
	return nil
}

func searchTiles(req *ts.Request, result *Report) error {
	query := strings.TrimSpace(req.FormValue("query"))
	if query == "" || len(query) > 60 {
		return &ts.Error{Code: ts.CodeInvalidRequest, Message: "Enter a title"}
	}
	area, err := tile("", req.FormValue("pixels"), "")
	if err != nil {
		return err
	}
	filter := ts.And(ts.Eq("Published", true), ts.Gt("Expires", now()))
	matches, err := areas.Search(query, &filter, 6, true)
	if err != nil {
		return err
	}
	for _, item := range matches.Items {
		result.Items = append(result.Items, item.Data)
	}
	nearest, err := areas.VectorSearch("Histogram", area.Histogram, 3, &filter)
	if err != nil {
		return err
	}
	ids := make([]string, len(nearest.Items))
	for i, hit := range nearest.Items {
		ids[i] = hit.ID
	}
	similar, err := areas.GetMany(ids, nil)
	if err != nil {
		return err
	}
	for _, doc := range similar {
		if doc != nil {
			doc.Data.Title = "Similar · " + doc.Data.Title
			result.Items = append(result.Items, doc.Data)
		}
	}
	counts, err := areas.Aggregate(ts.AggregateRequest{Where: &filter, Metrics: []any{ts.CountMetric("tiles")}})
	if err != nil {
		return err
	}
	total := 0
	if len(counts.Rows) > 0 {
		n, ok := counts.Rows[0]["tiles"].(float64)
		if !ok {
			return &ts.Error{Code: ts.CodeInternal, Message: "Missing tile count"}
		}
		total = int(n)
	}
	result.Results["Analytics and search"] = number(len(matches.Items)) + " text · " + number(len(nearest.Items)) + " similar · " + number(total) + " total"
	return nil
}

func save(req *ts.Request) *ts.Response {
	if len(req.Body) > 2048 || req.HeaderGet("X-Wall") != "studio" {
		return ts.Text(400, "Use the wall studio.")
	}
	if err := allow(req.User.ID); err != nil {
		return failure(err)
	}
	area, err := tile("", req.FormValue("pixels"), "")
	if err != nil {
		return failure(err)
	}
	if _, err = gallery.Insert(Bookmark{Owner: req.User.ID, Area: area.Pixels, Expires: area.Expires}); err != nil {
		return failure(err)
	}
	return ts.Text(200, "Saved for 15 minutes")
}
