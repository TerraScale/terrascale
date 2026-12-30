package main

import (
	"encoding/binary"
	"encoding/json"
	"net/url"
	"strconv"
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

//go:wasmimport terrascale ts_app_call
func hostTsAppCall(ptr unsafe.Pointer, length uint32) uint32

//go:wasmimport terrascale ts_auth
func hostTsAuth(ptr unsafe.Pointer, length uint32) uint32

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

func replyValue(reply hostReply) map[string]any {
	if !reply.OK {
		return map[string]any{"ok": false, "error": reply.Error}
	}
	var result any
	_ = json.Unmarshal(reply.Result, &result)
	return map[string]any{"ok": true, "result": result}
}

func replyJSON(reply hostReply) int32 {
	if !reply.OK {
		return writeJSON(errorStatus(reply), replyValue(reply))
	}
	return writeJSON(200, replyValue(reply))
}

func themeBase(meta map[string]any) string {
	if shared, ok := meta["sharedAssets"].(map[string]any); ok {
		if theme, ok := shared["theme"].(string); ok {
			return theme
		}
	}
	return ""
}

//go:wasmexport describe_manifest
func describeManifest() int32 {
	return writeOutput(map[string]any{
		"menu": []map[string]any{
			{
				"id":         "orders",
				"path":       "/orders",
				"icon":       "shopping-bag",
				"order":      10,
				"label":      map[string]string{"pt-BR": "Pedidos", "en": "Orders"},
				"permission": "retail.read",
			},
		},
		"permissions": []map[string]any{
			{"id": "retail.read", "label": "Read orders"},
		},
		"tools": []map[string]any{
			{
				"name":        "retail_orders",
				"export":      "handle_tool",
				"description": map[string]string{"pt-BR": "Gerencia pedidos", "en": "Inspect orders"},
				"input": map[string]any{
					"type": "object",
					"properties": map[string]any{
						"op":      map[string]any{"type": "string"},
						"id":      map[string]any{"type": "string"},
						"depth":   map[string]any{"type": "integer"},
						"nextApp": map[string]any{"type": "string"},
						"chain":   map[string]any{"type": "array", "items": map[string]any{"type": "string"}},
					},
					"required": []string{"op"},
				},
				"permission": "retail.read",
			},
		},
	}, nil)
}

//go:wasmexport handle_tool
func handleTool() int32 {
	meta, _, ok := decodeFrame(readInput())
	if !ok {
		return failWith("invalid ABI frame")
	}
	payload, _ := meta["payload"].(map[string]any)
	if payload == nil {
		payload = map[string]any{}
	}
	op := strField(payload, "op")
	if op == "recurse" {
		depth := 0
		if d, ok := payload["depth"].(float64); ok {
			depth = int(d)
		}
		chain := make([]string, 0, 8)
		if raw, ok := payload["chain"].([]any); ok {
			for _, item := range raw {
				if s, ok := item.(string); ok {
					chain = append(chain, s)
				}
			}
		}
		chain = append(chain, "retail")
		nextApp := strField(payload, "nextApp")
		if nextApp == "" {
			nextApp = "garage"
		}
		reply, _ := callHost(hostTsAppCall, map[string]any{
			"op":     "call",
			"app":    nextApp,
			"export": "handle_tool",
			"payload": map[string]any{
				"op":      "recurse",
				"depth":   depth + 1,
				"nextApp": "shell",
				"chain":   chain,
			},
		}, nil)
		if !reply.OK {
			return writeOutput(map[string]any{
				"result": map[string]any{
					"stopped": true,
					"app":     "retail",
					"depth":   depth,
					"chain":   chain,
					"error":   reply.Error,
				},
			}, nil)
		}
		var nested any
		_ = json.Unmarshal(reply.Result, &nested)
		return writeOutput(map[string]any{"result": nested}, nil)
	}
	if op == "read_order" {
		reply, _ := callHost(hostTsDb, map[string]any{
			"op":         "get",
			"database":   "main",
			"collection": "orders",
			"id":         strField(payload, "id"),
		}, nil)
		if !reply.OK {
			return writeOutput(map[string]any{
				"result": map[string]any{"ok": false, "app": "retail", "error": reply.Error},
			}, nil)
		}
		var doc any
		_ = json.Unmarshal(reply.Result, &doc)
		return writeOutput(map[string]any{
			"result": map[string]any{
				"ok":     true,
				"app":    "retail",
				"caller": meta["caller"],
				"user":   meta["user"],
				"tenant": meta["tenant"],
				"doc":    doc,
			},
		}, nil)
	}
	return writeOutput(map[string]any{
		"result": map[string]any{
			"app":     "retail",
			"caller":  meta["caller"],
			"user":    meta["user"],
			"tenant":  meta["tenant"],
			"payload": payload,
		},
	}, nil)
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
	theme := themeBase(meta)

	switch {
	case method == "GET" && (path == "/" || path == "/health"):
		return writeJSON(200, map[string]any{
			"app":          "retail",
			"version":      version,
			"mount":        strField(meta, "mount"),
			"path":         path,
			"query":        strField(meta, "query"),
			"host":         strField(meta, "host"),
			"tenant":       meta["tenant"],
			"user":         meta["user"],
			"sharedAssets": meta["sharedAssets"],
		})

	case method == "GET" && path == "/theme":
		html := `<!doctype html><html><head><link rel="stylesheet" href="` + theme + `/theme.css"></head><body data-app="retail">retail</body></html>`
		return writeOutput(map[string]any{
			"status": 200,
			"headers": [][2]string{
				{"content-type", "text/html; charset=utf-8"},
				{"x-theme-base", theme},
			},
		}, []byte(html))

	case method == "POST" && path == "/orders":
		var payload struct {
			ID   string         `json:"id"`
			Data map[string]any `json:"data"`
		}
		if err := json.Unmarshal(body, &payload); err != nil {
			return writeJSON(400, map[string]any{"error": "invalid_json"})
		}
		req := map[string]any{
			"op":         "insert",
			"database":   "main",
			"collection": "orders",
			"data":       payload.Data,
		}
		if payload.ID != "" {
			req["id"] = payload.ID
		}
		reply, _ := callHost(hostTsDb, req, nil)
		return replyJSON(reply)

	case method == "GET" && path == "/orders":
		if id := q.Get("id"); id != "" {
			reply, _ := callHost(hostTsDb, map[string]any{
				"op":         "get",
				"database":   "main",
				"collection": "orders",
				"id":         id,
			}, nil)
			return replyJSON(reply)
		}
		limit := 20
		if raw := q.Get("limit"); raw != "" {
			if n, err := strconv.Atoi(raw); err == nil && n > 0 {
				limit = n
			}
		}
		req := map[string]any{
			"op":         "query",
			"database":   "main",
			"collection": "orders",
			"limit":      limit,
		}
		if cursor := q.Get("cursor"); cursor != "" {
			req["cursor"] = cursor
		}
		reply, _ := callHost(hostTsDb, req, nil)
		return replyJSON(reply)

	case method == "POST" && path == "/probe-isolation":
		var probe struct {
			DocID         string `json:"docId"`
			Cursor        string `json:"cursor"`
			FileKey       string `json:"fileKey"`
			OtherTenantID string `json:"otherTenantId"`
		}
		if err := json.Unmarshal(body, &probe); err != nil {
			return writeJSON(400, map[string]any{"error": "invalid_json"})
		}
		dbGet, _ := callHost(hostTsDb, map[string]any{"op": "get", "database": "main", "collection": "orders", "id": probe.DocID}, nil)
		dbCursor, _ := callHost(hostTsDb, map[string]any{"op": "query", "database": "main", "collection": "orders", "limit": 10, "cursor": probe.Cursor}, nil)
		dbInsertForged, _ := callHost(hostTsDb, map[string]any{"op": "insert", "database": "main", "collection": "orders", "data": map[string]any{"title": "forged", "tenant_id": probe.OtherTenantID}}, nil)
		dbUpdateOther, _ := callHost(hostTsDb, map[string]any{"op": "update", "database": "main", "collection": "orders", "id": probe.DocID, "data": map[string]any{"title": "hijack"}}, nil)
		dbDeleteOther, _ := callHost(hostTsDb, map[string]any{"op": "delete", "database": "main", "collection": "orders", "id": probe.DocID}, nil)
		dbOpTenant, _ := callHost(hostTsDb, map[string]any{"op": "tenant", "externalId": probe.OtherTenantID}, nil)
		dbInclude, _ := callHost(hostTsDb, map[string]any{"op": "query", "database": "main", "collection": "orders", "include": []string{"customer"}}, nil)
		fileGet, _ := callHost(hostTsFiles, map[string]any{"op": "get", "bucket": "files", "key": probe.FileKey}, nil)
		fileHead, _ := callHost(hostTsFiles, map[string]any{"op": "head", "bucket": "files", "key": probe.FileKey}, nil)
		fileDelete, _ := callHost(hostTsFiles, map[string]any{"op": "delete", "bucket": "files", "key": probe.FileKey}, nil)
		fileTraversal, _ := callHost(hostTsFiles, map[string]any{"op": "get", "bucket": "files", "key": "../tenants/" + probe.OtherTenantID + "/" + probe.FileKey}, nil)
		return writeJSON(200, map[string]any{
			"dbGet":          replyValue(dbGet),
			"dbCursor":       replyValue(dbCursor),
			"dbInsertForged": replyValue(dbInsertForged),
			"dbUpdateOther":  replyValue(dbUpdateOther),
			"dbDeleteOther":  replyValue(dbDeleteOther),
			"dbOpTenant":     replyValue(dbOpTenant),
			"dbInclude":      replyValue(dbInclude),
			"fileGet":        replyValue(fileGet),
			"fileHead":       replyValue(fileHead),
			"fileDelete":     replyValue(fileDelete),
			"fileTraversal":  replyValue(fileTraversal),
		})

	case method == "POST" && path == "/files":
		ct := q.Get("contentType")
		if ct == "" {
			ct = "application/octet-stream"
		}
		reply, _ := callHost(hostTsFiles, map[string]any{
			"op":          "put",
			"bucket":      "files",
			"key":         q.Get("key"),
			"contentType": ct,
		}, body)
		return replyJSON(reply)

	case method == "GET" && path == "/files":
		reply, data := callHost(hostTsFiles, map[string]any{
			"op":     "get",
			"bucket": "files",
			"key":    q.Get("key"),
		}, nil)
		if !reply.OK {
			return replyJSON(reply)
		}
		var info struct {
			Sha256      string `json:"sha256"`
			SizeBytes   int64  `json:"sizeBytes"`
			ContentType string `json:"contentType"`
		}
		_ = json.Unmarshal(reply.Result, &info)
		ct := info.ContentType
		if ct == "" {
			ct = "application/octet-stream"
		}
		return writeOutput(map[string]any{
			"status": 200,
			"headers": [][2]string{
				{"content-type", ct},
				{"x-file-sha256", info.Sha256},
				{"x-file-size", strconv.FormatInt(info.SizeBytes, 10)},
			},
		}, data)

	case method == "GET" && path == "/files-list":
		reply, _ := callHost(hostTsFiles, map[string]any{
			"op":     "list",
			"bucket": "files",
			"prefix": q.Get("prefix"),
		}, nil)
		return replyJSON(reply)

	case method == "POST" && path == "/call":
		var input map[string]any
		if err := json.Unmarshal(body, &input); err != nil {
			return writeJSON(400, map[string]any{"error": "invalid_json"})
		}
		exp := strField(input, "export")
		if exp == "" {
			exp = "handle_tool"
		}
		reply, _ := callHost(hostTsAppCall, map[string]any{
			"op":      "call",
			"app":     strField(input, "app"),
			"export":  exp,
			"payload": input["payload"],
		}, nil)
		return replyJSON(reply)

	case method == "GET" && path == "/session":
		reply, _ := callHost(hostTsAuth, map[string]any{"op": "session"}, nil)
		return replyJSON(reply)

	case method == "GET" && path == "/log":
		reply, _ := callHost(hostTsLog, map[string]any{"op": "write", "level": "info", "message": "retail-vertical"}, nil)
		return replyJSON(reply)

	default:
		return writeJSON(404, map[string]any{"error": "not_found", "path": path, "method": method})
	}
}

func main() {}
