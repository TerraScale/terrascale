package main

import (
	"encoding/hex"
	ts "github.com/TerraScale/terrascale/sdk/guest-go"
)

func main() {}

//go:wasmexport handle
func handle() int32 {
	r := ts.NewRouter()
	full(r)
	r.Get("/ping", func(*ts.Request) *ts.Response { return ts.Text(200, "pong") })
	r.Get("/hello/{name}", func(req *ts.Request) *ts.Response { return ts.Text(200, "Hello "+req.PathValue("name")) })
	r.Get("/auth", ts.RequireUser(func(req *ts.Request) *ts.Response { return ts.Text(200, req.User.ID) }))
	r.Get("/hash", func(*ts.Request) *ts.Response {
		digest, err := ts.Crypto.Hash("sha256", []byte("abc"))
		if err != nil {
			return ts.Text(500, "hash failed")
		}
		return ts.Text(200, hex.EncodeToString(digest))
	})
	r.Get("/session", func(*ts.Request) *ts.Response {
		session, err := ts.Auth.Session()
		if err != nil || session.User != nil {
			return ts.Text(500, "session failed")
		}
		return ts.Text(200, "anonymous")
	})
	r.Post("/notes", func(*ts.Request) *ts.Response {
		notes := ts.CollectionOf[map[string]string]("notes")
		if _, err := notes.Insert(map[string]string{"title": "hello"}); err != nil {
			return ts.Text(500, "insert failed")
		}
		for page, err := range notes.Query().WhereEq("title", "hello").Limit(1).Pages() {
			if err != nil {
				return ts.Text(500, "query failed")
			}
			if len(page.Items) > 0 {
				return ts.Text(200, page.Items[0].Data["title"])
			}
		}
		return ts.Text(404, "empty")
	})
	r.Post("/files", func(*ts.Request) *ts.Response {
		bucket := ts.Files("files")
		if _, err := bucket.Put("sample", []byte("abcd"), "text/plain"); err != nil {
			return ts.Text(500, "put failed")
		}
		length := int64(2)
		_, body, err := bucket.GetRange("sample", 1, &length)
		if err != nil {
			return ts.Text(500, "read failed")
		}
		return ts.Text(200, string(body))
	})
	r.Post("/queue", func(*ts.Request) *ts.Response {
		if _, err := ts.Queues.Send("inbox", "hello", nil); err != nil {
			return ts.Text(500, "send failed")
		}
		batch, err := ts.Queues.Receive("inbox", 1, 60)
		if err != nil || len(batch) != 1 {
			return ts.Text(500, "receive failed")
		}
		message := batch[0]
		var text string
		if message.DecodePayload(&text) != nil || ts.Queues.Ack("inbox", message.ID, message.Lease) != nil {
			return ts.Text(500, "ack failed")
		}
		return ts.Text(200, text)
	})
	r.Post("/room", func(*ts.Request) *ts.Response {
		res, err := ts.Realtime.Publish("lobby", "note", "hello")
		if err != nil {
			return ts.Text(500, "publish failed")
		}
		return ts.Text(200, res.Delivered)
	})
	r.Post("/purge", func(*ts.Request) *ts.Response {
		res, err := ts.Realtime.PurgeCache([]string{"notes"}, nil)
		if err != nil {
			return ts.Text(500, "purge failed")
		}
		return ts.Text(200, res.Delivered)
	})
	return ts.DispatchHandle(r.Dispatch)
}
