package main

import (
	"encoding/json"
	"fmt"
	ts "github.com/TerraScale/terrascale/sdk/guest-go"
)

var started string

//go:wasmexport on_start
func start() int32 {
	return ts.HandleStart(func(e *ts.StartEvent) error { started = e.Instance.ID; return nil })
}

//go:wasmexport on_stop
func stop() int32 { return ts.HandleStop(func(*ts.StopEvent) error { started = ""; return nil }) }

//go:wasmexport before_upload
func upload() int32 {
	return ts.HandleUploadAuth(func(*ts.Request) *ts.Response { return ts.Text(200, "ok") })
}

//go:wasmexport handle_tool
func tool() int32 {
	return ts.HandleTool(func(input *ts.AppCallInput[any]) (any, error) { return input.Payload, nil })
}

func describe() (*ts.DescribeBuilder, error) {
	label := ts.TextI18n("Notas", "Notes")
	return ts.Describe().Menu(ts.MenuItem{ID: "notes", Path: "/notes", Label: label}).Permission("read", "Ler", "Read").Tool(ts.ToolDef{Name: "lookup", Export: "handle_tool", Description: label, Input: map[string]string{"type": "object"}}), nil
}

//go:wasmexport describe_manifest
func manifest() int32 { return ts.HandleDescribe(describe) }

func quote(e *ts.PaymentQuoteRequest) (*ts.PaymentQuote, error) {
	return &ts.PaymentQuote{Reference: e.Reference, Amount: 125, Currency: "usd", Title: "Note"}, nil
}
func confirm(e *ts.PaymentConfirmEvent) (*ts.PaymentConfirmResult, error) {
	return &ts.PaymentConfirmResult{Accepted: e.Receipt != ""}, nil
}

//go:wasmexport payment_quote
func paymentQuote() int32 { return ts.HandlePaymentQuote(quote) }

//go:wasmexport payment_confirm
func paymentConfirm() int32 { return ts.HandlePaymentConfirm(confirm) }

func consume(e *ts.QueueEvent[string]) string { return e.Payload }
func runJob(e *ts.JobEvent[string]) string    { return e.Payload }
func runCron(e *ts.CronEvent) string          { return e.Name }

//go:wasmexport on_queue_message
func queue() int32 {
	return ts.HandleQueue(func(e *ts.QueueEvent[string]) error { ts.Log.Info(consume(e), nil); return nil })
}

//go:wasmexport on_job
func job() int32 {
	return ts.HandleJob(func(e *ts.JobEvent[string]) error { ts.Log.Info(runJob(e), nil); return nil })
}

//go:wasmexport on_cron
func cron() int32 {
	return ts.HandleCron(func(e *ts.CronEvent) error { ts.Log.Info(runCron(e), nil); return nil })
}

func full(r *ts.Router) {
	get := func(path string, handler func(*ts.Request) string) {
		r.Get(path, func(req *ts.Request) *ts.Response { return ts.Text(200, handler(req)) })
	}
	post := func(path string, handler func(*ts.Request) string) {
		r.Post(path, func(req *ts.Request) *ts.Response { return ts.Text(200, handler(req)) })
	}
	get("/cookie", func(q *ts.Request) string { return q.CookieValue("theme") })
	post("/form", func(q *ts.Request) string { return q.FormValue("title") })
	post("/escape", func(q *ts.Request) string { return ts.EscapeHTML(string(q.Body)) })
	get("/shared", func(q *ts.Request) string { return q.SharedAsset("theme", "theme.css") })
	get("/links", func(*ts.Request) string { return ts.SignInURL("/notes") + " " + ts.SignOutURL("/notes") })
	r.Get("/cache", func(*ts.Request) *ts.Response { return ts.Text(200, "cached").CachePublic(60) })
	get("/instance", func(q *ts.Request) string {
		if q.Instance != nil && started != "" && started == q.Instance.ID {
			return "started"
		}
		return "missing"
	})
	post("/cursor", func(*ts.Request) string {
		notes := ts.CollectionOf[map[string]string]("notes")
		for range 2 {
			if _, err := notes.Insert(map[string]string{"title": "cursor"}); err != nil {
				return ts.ErrorCode(err)
			}
		}
		count := 0
		for page, err := range notes.Query().WhereEq("title", "cursor").Limit(1).Pages() {
			if err != nil {
				return ts.ErrorCode(err)
			}
			count += len(page.Items)
		}
		return fmt.Sprint(count)
	})
	post("/conflict", func(*ts.Request) string {
		notes := ts.CollectionOf[map[string]string]("notes")
		note, err := notes.Insert(map[string]string{"title": "first"})
		if err != nil {
			return ts.ErrorCode(err)
		}
		if _, err = notes.Update(note.ID, ts.Patch{"title": "second"}, nil); err != nil {
			return ts.ErrorCode(err)
		}
		_, err = notes.Update(note.ID, ts.Patch{"title": "third"}, &ts.UpdateOptions{ExpectedUpdatedAt: note.UpdatedAt})
		return ts.ErrorCode(err)
	})
	post("/upload", func(q *ts.Request) string {
		if len(q.Uploads) == 0 {
			return "missing"
		}
		return q.Uploads[0].FileName
	})
	get("/live", func(*ts.Request) string {
		d := ts.Live("render").Room("notes").Directive()
		return d.Kind + ":" + d.Room
	})
	get("/socket", func(*ts.Request) string { d := ts.Socket().Room("notes").Directive(); return d.Kind + ":" + d.Room[0] })
	get("/proxy", func(*ts.Request) string {
		d := ts.Proxy("https://example.invalid/").Transform("transform").Directive()
		return d.Kind + ":" + d.Transform
	})
	get("/manifest", func(*ts.Request) string {
		builder, _ := describe()
		d := builder.Build()
		return d.Menu[0].ID + ":" + d.Menu[0].Path + ":" + d.Permissions[0].ID + ":" + d.Tools[0].Name
	})
	post("/quote", func(q *ts.Request) string {
		v, _ := quote(&ts.PaymentQuoteRequest{Reference: string(q.Body)})
		return fmt.Sprintf("%s:%d:%s", v.Reference, v.Amount, v.Currency)
	})
	post("/confirm", func(q *ts.Request) string {
		v, _ := confirm(&ts.PaymentConfirmEvent{Receipt: string(q.Body)})
		if v.Accepted {
			return "200"
		}
		return "400"
	})
	post("/consumer", func(q *ts.Request) string { return consume(&ts.QueueEvent[string]{Payload: string(q.Body)}) })
	post("/job", func(q *ts.Request) string { return runJob(&ts.JobEvent[string]{Payload: string(q.Body)}) })
	post("/cron", func(q *ts.Request) string { return runCron(&ts.CronEvent{Name: string(q.Body)}) })
	post("/timing-error", func(*ts.Request) string {
		probe := fmt.Errorf("probe")
		err := func() (err error) {
			defer ts.Telemetry.SpanWithError("failure", &err)()
			return probe
		}()
		if err == probe {
			return "caught"
		}
		return "unexpected"
	})
	post("/timing", func(*ts.Request) string { defer ts.Telemetry.Span("timing")(); return "timed" })
	r.Post("/host/{module}/{op}", func(q *ts.Request) *ts.Response {
		var input map[string]json.RawMessage
		var op string
		if q.JSON(&input) != nil || json.Unmarshal(input["op"], &op) != nil || op != q.PathValue("op") {
			return ts.Text(400, "invalid operation")
		}
		module := q.PathValue("module")
		result, body, err := ts.CallHostRaw(module, input, []byte(q.HeaderGet("X-Probe-Body")))
		if err != nil {
			return ts.JSON(200, ts.Patch{"code": ts.ErrorCode(err)})
		}
		var value any = result
		if module == ts.ModuleSecrets {
			value = ts.Patch{"value": "[redacted]"}
		}
		return ts.JSON(200, ts.Patch{"result": value, "bytes": len(body)})
	})
}
