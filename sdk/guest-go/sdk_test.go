package ts

import (
	"bytes"
	"encoding/json"
	"testing"
)

func TestFrameAndMessagePackRoundTrip(t *testing.T) {
	input := map[string]any{
		"op":    "query",
		"limit": 25,
		"neg":   -42,
		"ok":    true,
		"empty": nil,
		"pi":    3.14159,
		"tags":  []string{"alpha", "beta"},
		"nested": map[string]any{
			"name": "cafe",
			"n":    0,
		},
	}
	body := []byte("raw-binary-\x00\xff")

	for _, format := range []byte{FormatJSON, FormatMessagePack} {
		raw, err := EncodeFrame(format, input, body)
		if err != nil {
			t.Fatalf("encode format=%d: %v", format, err)
		}
		frame, err := ReadFrame(raw)
		if err != nil {
			t.Fatalf("read format=%d: %v", format, err)
		}
		if frame.Format != format {
			t.Fatalf("format mismatch: got %d want %d", frame.Format, format)
		}
		if !bytes.Equal(frame.Body, body) {
			t.Fatalf("body mismatch for format %d", format)
		}
		var out map[string]any
		if err := DecodeMeta(frame, &out); err != nil {
			t.Fatalf("decode format=%d: %v", format, err)
		}
		if out["op"] != "query" || out["ok"] != true || out["empty"] != nil {
			t.Fatalf("unexpected decoded meta: %#v", out)
		}
		if int(out["neg"].(float64)) != -42 || int(out["limit"].(float64)) != 25 {
			t.Fatalf("unexpected ints: %#v", out)
		}
	}
}

func TestMessagePackRejectsForbiddenForms(t *testing.T) {
	cases := [][]byte{
		{0xc4, 0x01, 0x00},
		{0x81, 0xa1, 'a', 0xc4, 0x01, 0x00},
		{0x81, 0xa1, 'a', 0xd4, 0x01, 0x02},
		{0x81, 0xa1, 'a', 0xc1},
		{0x82, 0xa1, 'a', 0x01, 0xa1, 'a', 0x02},
		{0x81, 0x01, 0x02},
		{0x80, 0x00},
	}
	for i, c := range cases {
		if _, err := msgPackToJSON(c); err == nil {
			t.Fatalf("case %d unexpectedly succeeded", i)
		}
	}
}

func TestRouterMatchingMiddlewareAndPanic(t *testing.T) {
	r := NewRouter()
	var trace []string
	r.Use(func(next HandlerFunc) HandlerFunc {
		return func(req *Request) *Response {
			trace = append(trace, "mw1")
			return next(req)
		}
	})
	api := r.Group("/api", func(next HandlerFunc) HandlerFunc {
		return func(req *Request) *Response {
			trace = append(trace, "api")
			return next(req)
		}
	})
	api.Get("/items/{id}", func(req *Request) *Response {
		return Text(200, "item:"+req.PathValue("id"))
	})
	api.Get("/items/featured", func(_ *Request) *Response {
		return Text(200, "featured")
	})
	api.Get("/files/{path...}", func(req *Request) *Response {
		return Text(200, "file:"+req.PathValue("path"))
	})
	api.Get("/boom", func(_ *Request) *Response {
		panic("PANIC_MARKER_7391")
	})

	resp := r.Dispatch(&Request{Method: "GET", Path: "/api/items/featured"})
	if resp.Status != 200 || string(resp.Body) != "featured" {
		t.Fatalf("static precedence failed: %d %q", resp.Status, resp.Body)
	}
	resp = r.Dispatch(&Request{Method: "GET", Path: "/api/items/42"})
	if resp.Status != 200 || string(resp.Body) != "item:42" {
		t.Fatalf("param match failed: %d %q", resp.Status, resp.Body)
	}
	resp = r.Dispatch(&Request{Method: "GET", Path: "/api/files/a/b/c.txt"})
	if resp.Status != 200 || string(resp.Body) != "file:a/b/c.txt" {
		t.Fatalf("wildcard match failed: %d %q", resp.Status, resp.Body)
	}
	resp = r.Dispatch(&Request{Method: "HEAD", Path: "/api/items/42"})
	if resp.Status != 200 || len(resp.Body) != 0 {
		t.Fatalf("HEAD should strip body: %d %q", resp.Status, resp.Body)
	}
	resp = r.Dispatch(&Request{Method: "POST", Path: "/api/items/42"})
	if resp.Status != 405 || resp.HeaderGet("allow") == "" {
		t.Fatalf("expected 405 with allow header: %d %#v", resp.Status, resp.Headers)
	}
	var capturedPanic string
	var loggedErr string
	SetHostTransport(func(module string, raw []byte) ([]byte, error) {
		f, _ := ReadFrame(raw)
		meta, _ := FrameMetaJSON(f)
		if module == ModuleTelemetry {
			capturedPanic = string(meta)
		}
		if module == ModuleLog {
			loggedErr = string(meta)
		}
		return EncodeFrame(f.Format, map[string]any{"ok": true, "result": map[string]any{"id": "err-1"}}, nil)
	})
	defer SetHostTransport(nil)

	resp = r.Dispatch(&Request{Method: "GET", Path: "/api/boom"})
	if resp.Status != 500 || !bytes.Contains(resp.Body, []byte("internal error")) {
		t.Fatalf("panic recovery failed: %d %q", resp.Status, resp.Body)
	}
	if bytes.Contains(resp.Body, []byte("PANIC_MARKER_7391")) {
		t.Fatalf("panic marker leaked in response body: %q", resp.Body)
	}
	if !bytes.Contains([]byte(capturedPanic), []byte("PANIC_MARKER_7391")) {
		t.Fatalf("panic marker not captured by telemetry: %q", capturedPanic)
	}
	errResp := ErrorResponse(&Error{Code: CodeNotFound, Message: "DB_DETAIL_MARKER_442"})
	if errResp.Status != 404 || bytes.Contains(errResp.Body, []byte("DB_DETAIL_MARKER_442")) || !bytes.Contains(errResp.Body, []byte("not found")) {
		t.Fatalf("ErrorResponse leaked or wrong status: %d %q", errResp.Status, errResp.Body)
	}
	if !bytes.Contains([]byte(loggedErr), []byte("DB_DETAIL_MARKER_442")) {
		t.Fatalf("ErrorResponse detail not logged: %q", loggedErr)
	}
	if len(trace) == 0 || trace[0] != "mw1" || trace[1] != "api" {
		t.Fatalf("unexpected middleware order: %v", trace)
	}
	qr := &Request{Query: "a=hello+world&b=%2Fpath%3F1&c=1&c=2"}
	if qr.QueryParam("a") != "hello world" || qr.QueryParam("b") != "/path?1" || len(qr.QueryValues()["c"]) != 2 {
		t.Fatalf("unexpected query parsing: %#v", qr.QueryValues())
	}
}

func (r *Response) HeaderGet(name string) string {
	for _, h := range r.Headers {
		if h[0] == name {
			return h[1]
		}
	}
	return ""
}

func TestDirectivesAndExports(t *testing.T) {
	live := Live("render_live").Watch("products", Eq("active", true)).Room("shop").Share("k").Response()
	if live.Status != 200 {
		t.Fatalf("live status: %d", live.Status)
	}
	proxy := Proxy("https://api.example.com").Method("POST").SecretHeader("authorization", "Bearer {{k}}").Response()
	if proxy.Status != 200 {
		t.Fatalf("proxy status: %d", proxy.Status)
	}
	sock := Socket().Room("r1", "r2").Subprotocol("v1").Response()
	if sock.Status != 200 {
		t.Fatalf("socket status: %d", sock.Status)
	}

	in, _ := EncodeFrame(FormatMessagePack, map[string]any{"connection": "c1", "rooms": []string{"r1"}, "binary": true}, []byte("hi"))
	SetTestInput(in)
	rc := HandleSocketMessage(func(msg *SocketMessage) (*SocketOutput, error) {
		return NewSocketOutput().SendBinary(msg.Connection, []byte{1, 2, 3}).Broadcast("r1", "yo", true), nil
	})
	if rc != 0 {
		_, emsg := TestOutput()
		t.Fatalf("socket message export failed: %s", emsg)
	}
	outBytes, _ := TestOutput()
	outFrame, err := ReadFrame(outBytes)
	if err != nil {
		t.Fatalf("read socket output frame: %v", err)
	}
	if !bytes.Equal(outFrame.Body, []byte{1, 2, 3}) {
		t.Fatalf("unexpected socket binary body: %v", outFrame.Body)
	}
	var sout SocketOutput
	if err := DecodeMeta(outFrame, &sout); err != nil {
		t.Fatalf("decode socket output: %v", err)
	}
	if len(sout.Parts) != 1 || sout.Parts[0] != 3 || len(sout.Actions) != 2 {
		t.Fatalf("unexpected socket actions: %#v", sout)
	}
}

func TestAllTenHostClientsBothFormats(t *testing.T) {
	type Item struct {
		Name string `json:"name"`
	}
	for _, format := range []byte{FormatJSON, FormatMessagePack} {
		SetWireFormat(format)
		var seen []string
		SetHostTransport(func(module string, raw []byte) ([]byte, error) {
			seen = append(seen, module)
			frame, err := ReadFrame(raw)
			if err != nil {
				return nil, err
			}
			var meta map[string]any
			if err := DecodeMeta(frame, &meta); err != nil {
				return nil, err
			}
			op := meta["op"].(string)
			switch module + ":" + op {
			case "ts_db:insert":
				return EncodeFrame(frame.Format, map[string]any{"ok": true, "result": map[string]any{"id": "1", "data": meta["data"]}}, nil)
			case "ts_db:query":
				return EncodeFrame(frame.Format, map[string]any{"ok": true, "result": map[string]any{"items": []any{map[string]any{"id": "1", "data": map[string]any{"name": "widget"}}}}}, nil)
			case "ts_files:put":
				return EncodeFrame(frame.Format, map[string]any{"ok": true, "result": map[string]any{"key": meta["key"], "sizeBytes": len(frame.Body), "contentType": "text/plain"}}, nil)
			case "ts_files:get":
				return EncodeFrame(frame.Format, map[string]any{"ok": true, "result": map[string]any{"key": meta["key"], "sizeBytes": 2, "contentType": "text/plain"}}, []byte("ok"))
			case "ts_queues:send":
				return EncodeFrame(frame.Format, map[string]any{"ok": true, "result": map[string]any{"id": "q1"}}, nil)
			case "ts_jobs:schedule":
				return EncodeFrame(frame.Format, map[string]any{"ok": true, "result": map[string]any{"id": "j1", "dueAt": "2026-12-29T00:00:00Z"}}, nil)
			case "ts_auth:session":
				return EncodeFrame(frame.Format, map[string]any{"ok": true, "result": map[string]any{"user": map[string]any{"id": "u1"}}}, nil)
			case "ts_secrets:get":
				return EncodeFrame(frame.Format, map[string]any{"ok": true, "result": map[string]any{"value": "sec"}}, nil)
			case "ts_http_fetch:fetch":
				return EncodeFrame(frame.Format, map[string]any{"ok": true, "result": map[string]any{"status": 200, "headers": []any{}}}, []byte("pong"))
			case "ts_crypto:hash":
				return EncodeFrame(frame.Format, map[string]any{"ok": true, "result": map[string]any{}}, []byte{0xde, 0xad})
			case "ts_realtime:publish":
				return EncodeFrame(frame.Format, map[string]any{"ok": true, "result": map[string]any{"delivered": "accepted"}}, nil)
			case "ts_log:write":
				return EncodeFrame(frame.Format, map[string]any{"ok": true, "result": map[string]any{"accepted": true, "truncated": false}}, nil)
			default:
				return EncodeFrame(frame.Format, map[string]any{"ok": false, "error": map[string]any{"code": CodeNotFound, "message": "missing", "retryable": false}}, nil)
			}
		})

		col := CollectionOf[Item]("items")
		q1 := col.Query().WhereEq("name", "a")
		q2 := q1.WhereEq("name", "b")
		if bytes.Equal(mustJSON(q1.where), mustJSON(q2.where)) {
			t.Fatalf("QueryBuilder was mutated")
		}
		if _, err := col.Insert(Item{Name: "widget"}); err != nil {
			t.Fatalf("db insert: %v", err)
		}
		page, err := q1.Run()
		if err != nil || len(page.Items) != 1 || page.Items[0].Data.Name != "widget" {
			t.Fatalf("db query: %v %#v", err, page)
		}
		if _, err := Files("files").Put("a.txt", []byte("ok"), "text/plain"); err != nil {
			t.Fatalf("files put: %v", err)
		}
		if _, b, err := Files("files").Get("a.txt"); err != nil || string(b) != "ok" {
			t.Fatalf("files get: %v %q", err, b)
		}
		if _, err := Queues.Send("orders", map[string]any{"x": 1}, nil); err != nil {
			t.Fatalf("queues send: %v", err)
		}
		if _, err := Jobs.ScheduleAfter("on_cron", nil, 10, ""); err != nil {
			t.Fatalf("jobs schedule: %v", err)
		}
		if s, err := Auth.Session(); err != nil || s.User == nil || s.User.ID != "u1" {
			t.Fatalf("auth session: %v %#v", err, s)
		}
		if v, err := Secrets.Get("k"); err != nil || v != "sec" {
			t.Fatalf("secrets get: %v %q", err, v)
		}
		if fr, err := Fetch.Get("https://api.example.com"); err != nil || string(fr.Body) != "pong" {
			t.Fatalf("fetch get: %v", err)
		}
		if h, err := Crypto.Hash("sha256", []byte("x")); err != nil || len(h) != 2 {
			t.Fatalf("crypto hash: %v", err)
		}
		if _, err := Realtime.Publish("room", "ev", nil); err != nil {
			t.Fatalf("realtime publish: %v", err)
		}
		if lr, err := Log.Write("info", "hi", nil); err != nil || !lr.Accepted {
			t.Fatalf("log write: %v", err)
		}
		if _, err := col.Get("missing", nil); !IsNotFound(err) || HTTPStatusForError(err) != 404 {
			t.Fatalf("expected typed not_found error, got %v", err)
		}
		if len(seen) < 12 {
			t.Fatalf("expected all 10 modules called, got %v", seen)
		}
	}
	SetWireFormat(FormatJSON)
}

func mustJSON(v any) []byte {
	b, _ := json.Marshal(v)
	return b
}
