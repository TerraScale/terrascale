package main

import (
	"encoding/base64"
	"encoding/binary"
	"encoding/json"
	"net/url"
	"strconv"
	"strings"
	"unsafe"
)

//go:wasmimport terrascale input_len
func inputLength() uint32

//go:wasmimport terrascale input_read
func inputRead(ptr unsafe.Pointer)

//go:wasmimport terrascale output_write
func outputWrite(ptr unsafe.Pointer, length uint32)

//go:wasmimport terrascale error_write
func errorWrite(ptr unsafe.Pointer, length uint32)

//go:wasmimport terrascale response_read
func responseRead(ptr unsafe.Pointer)

//go:wasmimport terrascale ts_db
func hostTsDb(ptr unsafe.Pointer, length uint32) uint32

//go:wasmimport terrascale ts_files
func hostTsFiles(ptr unsafe.Pointer, length uint32) uint32

//go:wasmimport terrascale ts_queues
func hostTsQueues(ptr unsafe.Pointer, length uint32) uint32

//go:wasmimport terrascale ts_jobs
func hostTsJobs(ptr unsafe.Pointer, length uint32) uint32

//go:wasmimport terrascale ts_secrets
func hostTsSecrets(ptr unsafe.Pointer, length uint32) uint32

//go:wasmimport terrascale ts_http_fetch
func hostTsHttpFetch(ptr unsafe.Pointer, length uint32) uint32

//go:wasmimport terrascale ts_crypto
func hostTsCrypto(ptr unsafe.Pointer, length uint32) uint32

//go:wasmimport terrascale ts_realtime
func hostTsRealtime(ptr unsafe.Pointer, length uint32) uint32

//go:wasmimport terrascale ts_log
func hostTsLog(ptr unsafe.Pointer, length uint32) uint32

type hostReply struct {
	OK     bool            `json:"ok"`
	Result json.RawMessage `json:"result,omitempty"`
	Error  *struct {
		Code      string `json:"code"`
		Message   string `json:"message"`
		Retryable bool   `json:"retryable"`
	} `json:"error,omitempty"`
}

func readInput() []byte {
	buf := make([]byte, inputLength())
	inputRead(unsafe.Pointer(unsafe.SliceData(buf)))
	return buf
}

func encodeFrame(meta any, body []byte) []byte {
	metaBytes, err := json.Marshal(meta)
	if err != nil {
		metaBytes = []byte("{}")
	}
	frame := make([]byte, 8+len(metaBytes)+len(body))
	frame[0] = 1
	binary.LittleEndian.PutUint32(frame[4:8], uint32(len(metaBytes)))
	copy(frame[8:], metaBytes)
	copy(frame[8+len(metaBytes):], body)
	return frame
}

func decodeFrame(frame []byte) (map[string]any, []byte, bool) {
	if len(frame) < 8 || frame[0] != 1 {
		return nil, nil, false
	}
	metaLen := int(binary.LittleEndian.Uint32(frame[4:8]))
	if 8+metaLen > len(frame) {
		return nil, nil, false
	}
	var meta map[string]any
	if err := json.Unmarshal(frame[8:8+metaLen], &meta); err != nil {
		return nil, nil, false
	}
	return meta, frame[8+metaLen:], true
}

func callHost(fn func(unsafe.Pointer, uint32) uint32, meta any, body []byte) (hostReply, []byte) {
	reqFrame := encodeFrame(meta, body)
	n := fn(unsafe.Pointer(unsafe.SliceData(reqFrame)), uint32(len(reqFrame)))
	respFrame := make([]byte, n)
	if n != 0 {
		responseRead(unsafe.Pointer(unsafe.SliceData(respFrame)))
	}
	if len(respFrame) < 8 {
		return hostReply{OK: false}, nil
	}
	metaLen := int(binary.LittleEndian.Uint32(respFrame[4:8]))
	if 8+metaLen > len(respFrame) {
		return hostReply{OK: false}, nil
	}
	var reply hostReply
	_ = json.Unmarshal(respFrame[8:8+metaLen], &reply)
	return reply, respFrame[8+metaLen:]
}

func writeOutput(meta any, body []byte) int32 {
	frame := encodeFrame(meta, body)
	outputWrite(unsafe.Pointer(unsafe.SliceData(frame)), uint32(len(frame)))
	return 0
}

func writeJSON(status int, payload any, extraHeaders ...[2]string) int32 {
	body, err := json.Marshal(payload)
	if err != nil {
		body = []byte(`{"error":"marshal"}`)
	}
	headers := make([][2]string, 0, 1+len(extraHeaders))
	headers = append(headers, [2]string{"content-type", "application/json"})
	headers = append(headers, extraHeaders...)
	return writeOutput(map[string]any{"status": status, "headers": headers}, body)
}

func failWith(msg string) int32 {
	errorWrite(unsafe.Pointer(unsafe.StringData(msg)), uint32(len(msg)))
	return 1
}

func strField(m map[string]any, key string) string {
	if v, ok := m[key].(string); ok {
		return v
	}
	return ""
}

func queryValues(raw string) url.Values {
	q, err := url.ParseQuery(raw)
	if err != nil {
		return url.Values{}
	}
	return q
}

func errorStatus(reply hostReply) int {
	if reply.Error == nil {
		return 500
	}
	switch reply.Error.Code {
	case "invalid_request":
		return 400
	case "not_found":
		return 404
	case "forbidden", "blocked_address":
		return 403
	case "conflict":
		return 409
	case "precondition_failed":
		return 412
	case "limit_exceeded", "quota_exceeded":
		return 429
	case "timeout":
		return 504
	default:
		return 502
	}
}

func replyJSON(reply hostReply) int32 {
	if !reply.OK {
		return writeJSON(errorStatus(reply), map[string]any{"ok": false, "error": reply.Error})
	}
	var result any
	_ = json.Unmarshal(reply.Result, &result)
	return writeJSON(200, map[string]any{"ok": true, "result": result})
}

func noteCount(version string) (int, string) {
	reply, _ := callHost(hostTsDb, map[string]any{
		"op":         "query",
		"database":   "main",
		"collection": "notes",
		"limit":      50,
	}, nil)
	if !reply.OK {
		return 0, "error"
	}
	var page struct {
		Items []struct {
			ID   string         `json:"id"`
			Data map[string]any `json:"data"`
		} `json:"items"`
	}
	_ = json.Unmarshal(reply.Result, &page)
	latest := ""
	if len(page.Items) > 0 {
		if t, ok := page.Items[len(page.Items)-1].Data["title"].(string); ok {
			latest = t
		}
	}
	return len(page.Items), latest
}

func escapeHTML(s string) string {
	r := strings.NewReplacer("&", "&amp;", "<", "&lt;", ">", "&gt;", `"`, "&quot;")
	return r.Replace(s)
}

//go:wasmexport handle
func handle() int32 {
	meta, body, ok := decodeFrame(readInput())
	if !ok {
		return failWith("invalid ABI frame")
	}
	method := strField(meta, "method")
	path := strField(meta, "path")
	q := queryValues(strField(meta, "query"))
	version := strField(meta, "version")
	mount := strField(meta, "mount")

	switch {
	case method == "GET" && (path == "/" || path == "/health"):
		return writeJSON(200, map[string]any{
			"app":     "go",
			"version": version,
			"mount":   mount,
			"path":    path,
			"query":   strField(meta, "query"),
			"host":    strField(meta, "host"),
			"tenant":  meta["tenant"],
			"user":    meta["user"],
		})

	case path == "/tenant":
		tReply, _ := callHost(hostTsDb, map[string]any{"op": "tenant"}, nil)
		if !tReply.OK {
			return replyJSON(tReply)
		}
		var resolved any
		_ = json.Unmarshal(tReply.Result, &resolved)
		if method == "POST" {
			var payload map[string]any
			_ = json.Unmarshal(body, &payload)
			ins, _ := callHost(hostTsDb, map[string]any{
				"op":         "insert",
				"database":   "tenant",
				"collection": "notes",
				"id":         payload["id"],
				"data":       payload["data"],
			}, nil)
			if !ins.OK {
				return replyJSON(ins)
			}
			var doc any
			_ = json.Unmarshal(ins.Result, &doc)
			return writeJSON(200, map[string]any{"ok": true, "tenant": meta["tenant"], "resolved": resolved, "doc": doc})
		}
		qReply, _ := callHost(hostTsDb, map[string]any{
			"op":         "query",
			"database":   "tenant",
			"collection": "notes",
			"limit":      20,
		}, nil)
		if !qReply.OK {
			return replyJSON(qReply)
		}
		var page any
		_ = json.Unmarshal(qReply.Result, &page)
		return writeJSON(200, map[string]any{"ok": true, "tenant": meta["tenant"], "resolved": resolved, "page": page})

	case method == "POST" && path == "/db":
		var payload struct {
			Database   string         `json:"database"`
			Collection string         `json:"collection"`
			ID         string         `json:"id"`
			Data       map[string]any `json:"data"`
		}
		if err := json.Unmarshal(body, &payload); err != nil {
			return writeJSON(400, map[string]any{"error": "invalid_json"})
		}
		if payload.Database == "" {
			payload.Database = "main"
		}
		req := map[string]any{
			"op":         "insert",
			"database":   payload.Database,
			"collection": payload.Collection,
			"data":       payload.Data,
		}
		if payload.ID != "" {
			req["id"] = payload.ID
		}
		reply, _ := callHost(hostTsDb, req, nil)
		return replyJSON(reply)

	case method == "GET" && path == "/db":
		db := q.Get("database")
		if db == "" {
			db = "main"
		}
		collection := q.Get("collection")
		if collection == "" {
			collection = "notes"
		}
		if id := q.Get("id"); id != "" {
			reply, _ := callHost(hostTsDb, map[string]any{
				"op":         "get",
				"database":   db,
				"collection": collection,
				"id":         id,
			}, nil)
			return replyJSON(reply)
		}
		reply, _ := callHost(hostTsDb, map[string]any{
			"op":         "query",
			"database":   db,
			"collection": collection,
			"limit":      50,
		}, nil)
		return replyJSON(reply)

	case method == "POST" && path == "/files":
		key := q.Get("key")
		ct := q.Get("contentType")
		if ct == "" {
			ct = "application/octet-stream"
		}
		reply, _ := callHost(hostTsFiles, map[string]any{
			"op":          "put",
			"bucket":      "files",
			"key":         key,
			"contentType": ct,
		}, body)
		return replyJSON(reply)

	case method == "GET" && path == "/files":
		key := q.Get("key")
		reply, data := callHost(hostTsFiles, map[string]any{
			"op":     "get",
			"bucket": "files",
			"key":    key,
		}, nil)
		if !reply.OK {
			return replyJSON(reply)
		}
		var obj struct {
			Sha256      string `json:"sha256"`
			SizeBytes   int64  `json:"sizeBytes"`
			ContentType string `json:"contentType"`
		}
		_ = json.Unmarshal(reply.Result, &obj)
		ct := obj.ContentType
		if ct == "" {
			ct = "application/octet-stream"
		}
		return writeOutput(map[string]any{
			"status": 200,
			"headers": [][2]string{
				{"content-type", ct},
				{"x-file-sha256", obj.Sha256},
				{"x-file-size", strconv.FormatInt(obj.SizeBytes, 10)},
			},
		}, data)

	case method == "DELETE" && path == "/files":
		reply, _ := callHost(hostTsFiles, map[string]any{
			"op":     "delete",
			"bucket": "files",
			"key":    q.Get("key"),
		}, nil)
		return replyJSON(reply)

	case method == "GET" && path == "/files-list":
		reply, _ := callHost(hostTsFiles, map[string]any{
			"op":     "list",
			"bucket": "files",
			"prefix": q.Get("prefix"),
		}, nil)
		return replyJSON(reply)

	case method == "GET" && path == "/secrets":
		reply, _ := callHost(hostTsSecrets, map[string]any{
			"op":   "get",
			"name": q.Get("name"),
		}, nil)
		return replyJSON(reply)

	case method == "POST" && path == "/crypto/sign-xml":
		alg := q.Get("alg")
		if alg == "" {
			alg = "rsa-sha256"
		}
		reply, signed := callHost(hostTsCrypto, map[string]any{
			"op":          "signXml",
			"certificate": q.Get("cert"),
			"referenceId": q.Get("ref"),
			"algorithm":   alg,
		}, body)
		if !reply.OK {
			return replyJSON(reply)
		}
		var info struct {
			CertificateNotAfter string `json:"certificateNotAfter"`
		}
		_ = json.Unmarshal(reply.Result, &info)
		return writeOutput(map[string]any{
			"status": 200,
			"headers": [][2]string{
				{"content-type", "application/xml"},
				{"x-cert-not-after", info.CertificateNotAfter},
			},
		}, signed)

	case method == "POST" && path == "/fetch":
		var payload struct {
			URL               string      `json:"url"`
			Method            string      `json:"method"`
			ClientCertificate string      `json:"clientCertificate"`
			Headers           [][2]string `json:"headers"`
			SecretHeaders     [][2]string `json:"secretHeaders"`
			Body              string      `json:"body"`
		}
		if err := json.Unmarshal(body, &payload); err != nil {
			return writeJSON(400, map[string]any{"error": "invalid_json"})
		}
		req := map[string]any{"op": "fetch", "url": payload.URL}
		if payload.Method != "" {
			req["method"] = payload.Method
		}
		if payload.ClientCertificate != "" {
			req["clientCertificate"] = payload.ClientCertificate
		}
		if len(payload.Headers) > 0 {
			req["headers"] = payload.Headers
		}
		if len(payload.SecretHeaders) > 0 {
			req["secretHeaders"] = payload.SecretHeaders
		}
		reply, respBody := callHost(hostTsHttpFetch, req, []byte(payload.Body))
		if !reply.OK {
			return writeJSON(errorStatus(reply), map[string]any{"ok": false, "error": reply.Error})
		}
		var result struct {
			Status  int         `json:"status"`
			Headers [][2]string `json:"headers"`
		}
		_ = json.Unmarshal(reply.Result, &result)
		return writeJSON(200, map[string]any{
			"ok":         true,
			"status":     result.Status,
			"headers":    result.Headers,
			"body":       string(respBody),
			"bodyBase64": base64.StdEncoding.EncodeToString(respBody),
		})

	case method == "POST" && path == "/upload":
		return writeJSON(200, map[string]any{
			"uploads": meta["uploads"],
			"fields":  meta["fields"],
			"version": version,
		})

	case method == "GET" && path == "/live":
		count, latest := noteCount(version)
		room := q.Get("room")
		if room == "" {
			room = "updates"
		}
		html := `<div id="live-view" data-version="` + escapeHTML(version) + `" data-count="` + strconv.Itoa(count) + `">` + escapeHTML(latest) + `</div>`
		return writeOutput(map[string]any{
			"status": 200,
			"directive": map[string]any{
				"kind":     "live",
				"watch":    []map[string]any{{"database": "main", "collection": "notes"}},
				"room":     room,
				"render":   "render_live",
				"selector": "#live-view",
				"html":     html,
				"signals":  map[string]any{"count": count, "version": version, "latest": latest},
				"state":    map[string]any{"room": room},
			},
		}, nil)

	case method == "POST" && path == "/realtime/publish":
		var payload struct {
			Room  string `json:"room"`
			Event string `json:"event"`
			Data  any    `json:"data"`
		}
		if err := json.Unmarshal(body, &payload); err != nil {
			return writeJSON(400, map[string]any{"error": "invalid_json"})
		}
		reply, _ := callHost(hostTsRealtime, map[string]any{
			"op":    "publish",
			"room":  payload.Room,
			"event": payload.Event,
			"data":  payload.Data,
		}, nil)
		return replyJSON(reply)

	case path == "/proxy":
		target := q.Get("url")
		dir := map[string]any{
			"kind":   "proxy",
			"url":    target,
			"method": "GET",
		}
		if q.Get("transform") == "1" {
			dir["transform"] = "transform_stream"
		}
		return writeOutput(map[string]any{"status": 200, "directive": dir}, nil)

	case method == "POST" && path == "/jobs":
		var payload map[string]any
		if err := json.Unmarshal(body, &payload); err != nil {
			return writeJSON(400, map[string]any{"error": "invalid_json"})
		}
		reply, _ := callHost(hostTsJobs, payload, nil)
		return replyJSON(reply)

	case method == "POST" && path == "/queue/send":
		var payload struct {
			Queue        string `json:"queue"`
			Payload      any    `json:"payload"`
			DelaySeconds int    `json:"delaySeconds"`
			DedupeKey    string `json:"dedupeKey"`
		}
		if err := json.Unmarshal(body, &payload); err != nil {
			return writeJSON(400, map[string]any{"error": "invalid_json"})
		}
		if payload.Queue == "" {
			payload.Queue = "orders"
		}
		req := map[string]any{
			"op":      "send",
			"queue":   payload.Queue,
			"payload": payload.Payload,
		}
		if payload.DelaySeconds > 0 {
			req["delaySeconds"] = payload.DelaySeconds
		}
		if payload.DedupeKey != "" {
			req["dedupeKey"] = payload.DedupeKey
		}
		reply, _ := callHost(hostTsQueues, req, nil)
		return replyJSON(reply)

	case method == "GET" && path == "/queue/items":
		reply, _ := callHost(hostTsDb, map[string]any{
			"op":         "query",
			"database":   "main",
			"collection": "queue_runs",
			"limit":      50,
		}, nil)
		return replyJSON(reply)

	case method == "GET" && path == "/cron/items":
		reply, _ := callHost(hostTsDb, map[string]any{
			"op":         "query",
			"database":   "main",
			"collection": "cron_runs",
			"limit":      50,
		}, nil)
		return replyJSON(reply)

	case method == "GET" && path == "/isolation/probe":
		dbProbe, _ := callHost(hostTsDb, map[string]any{"op": "get", "database": "other", "collection": "notes", "id": "x"}, nil)
		fileProbe, _ := callHost(hostTsFiles, map[string]any{"op": "get", "bucket": "other", "key": "x"}, nil)
		secProbe, _ := callHost(hostTsSecrets, map[string]any{"op": "get", "name": "NON_EXISTENT"}, nil)
		return writeJSON(200, map[string]any{
			"db":     dbProbe.Error,
			"file":   fileProbe.Error,
			"secret": secProbe.Error,
		})

	case method == "GET" && path == "/log":
		reply, _ := callHost(hostTsLog, map[string]any{
			"op":      "write",
			"level":   "info",
			"message": "wasm-e2e-log",
			"fields":  map[string]any{"path": path, "token": "should-be-scrubbed"},
		}, nil)
		return replyJSON(reply)

	default:
		if code, handled := handlePaymentRoute(method, path, q, meta); handled {
			return code
		}
		return writeJSON(404, map[string]any{"error": "not_found", "path": path, "method": method})
	}
}

//go:wasmexport render_live
func renderLive() int32 {
	meta, _, ok := decodeFrame(readInput())
	if !ok {
		return failWith("invalid render_live frame")
	}
	version := strField(meta, "version")
	event := strField(meta, "event")
	count, latest := noteCount(version)
	msgData := meta["message"]
	html := `<div id="live-view" data-version="` + escapeHTML(version) + `" data-count="` + strconv.Itoa(count) + `" data-event="` + escapeHTML(event) + `">` + escapeHTML(latest) + `</div>`
	events := []map[string]any{
		{"type": "elements", "selector": "#live-view", "html": html},
		{"type": "signals", "signals": map[string]any{"count": count, "version": version, "latest": latest, "event": event, "message": msgData}},
	}
	return writeOutput(map[string]any{"events": events, "state": meta["state"]}, nil)
}

//go:wasmexport transform_stream
func transformStream() int32 {
	meta, _, ok := decodeFrame(readInput())
	if !ok {
		return failWith("invalid transform_stream frame")
	}
	ev := strField(meta, "event")
	data := strField(meta, "data")
	return writeOutput(map[string]any{
		"events": []map[string]any{{"event": ev, "data": "tx:" + data}},
		"state":  meta["state"],
	}, nil)
}

//go:wasmexport on_ws_connect
func onWsConnect() int32 {
	meta, _, ok := decodeFrame(readInput())
	if !ok {
		return failWith("invalid on_ws_connect frame")
	}
	q := queryValues(strField(meta, "query"))
	if q.Get("deny") == "1" {
		return writeJSON(403, map[string]any{"error": "socket_denied"})
	}
	room := q.Get("room")
	if room == "" {
		room = "chat"
	}
	return writeOutput(map[string]any{
		"status": 200,
		"directive": map[string]any{
			"kind":  "socket",
			"room":  []string{room},
			"state": map[string]any{"room": room},
		},
	}, nil)
}

//go:wasmexport on_ws_message
func onWsMessage() int32 {
	meta, body, ok := decodeFrame(readInput())
	if !ok {
		return failWith("invalid on_ws_message frame")
	}
	text := string(body)
	actions := make([]map[string]any, 0, 4)
	if rooms, ok := meta["rooms"].([]any); ok {
		for _, r := range rooms {
			if name, ok := r.(string); ok {
				actions = append(actions, map[string]any{
					"type":       "broadcast",
					"room":       name,
					"exceptSelf": true,
					"data":       "room:" + text,
				})
			}
		}
	}
	actions = append(actions, map[string]any{"type": "send", "data": "ack:" + text})
	return writeOutput(map[string]any{"actions": actions, "state": meta["state"]}, nil)
}

//go:wasmexport on_ws_close
func onWsClose() int32 {
	return writeOutput(map[string]any{"actions": []map[string]any{}}, nil)
}

//go:wasmexport on_cron
func onCron() int32 {
	meta, _, ok := decodeFrame(readInput())
	if !ok {
		return failWith("invalid on_cron frame")
	}
	reply, _ := callHost(hostTsDb, map[string]any{
		"op":         "insert",
		"database":   "main",
		"collection": "cron_runs",
		"data": map[string]any{
			"name":        meta["name"],
			"scheduledAt": meta["scheduledAt"],
			"attempt":     meta["attempt"],
		},
	}, nil)
	if !reply.OK {
		return failWith("cron insert failed")
	}
	return writeOutput(map[string]any{"status": 200}, nil)
}

//go:wasmexport on_job
func onJob() int32 {
	return writeOutput(map[string]any{}, nil)
}

//go:wasmexport on_queue_message
func onQueueMessage() int32 {
	meta, _, ok := decodeFrame(readInput())
	if !ok {
		return failWith("invalid on_queue_message frame")
	}
	reply, _ := callHost(hostTsDb, map[string]any{
		"op":         "insert",
		"database":   "main",
		"collection": "queue_runs",
		"data": map[string]any{
			"queue":     meta["queue"],
			"messageId": meta["id"],
			"attempt":   meta["attempt"],
			"payload":   meta["payload"],
		},
	}, nil)
	if !reply.OK {
		return failWith("queue insert failed")
	}
	return writeOutput(map[string]any{"status": 200}, nil)
}

//go:wasmexport before_upload
func beforeUpload() int32 {
	meta, _, ok := decodeFrame(readInput())
	if !ok {
		return failWith("invalid before_upload frame")
	}
	q := queryValues(strField(meta, "query"))
	if q.Get("deny") == "1" {
		return writeJSON(403, map[string]any{"error": "upload_denied"})
	}
	return writeOutput(map[string]any{"status": 200}, nil)
}

func main() {}
