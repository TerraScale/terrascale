package terrascale

import (
	"cmp"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"net/http"
	"net/http/httptest"
	"slices"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"
)

type qjDoc struct {
	id        string
	createdAt string
	updatedAt string
	data      map[string]any
}

type qjServer struct {
	mu                sync.Mutex
	server            *httptest.Server
	regions           []string
	dbGets            int
	collections       map[string]CollectionDefinition
	docs              map[string]map[string]*qjDoc
	seq               int64
	createCollStatus  int
	createCollCode    string
	createIndexStatus int
	onRequest         func(method, path string, body map[string]any) (int, any, bool)
	lastListReq       map[string]any
	lastQueryReq      map[string]any
}

func newQJServer(t *testing.T, regions []string) *qjServer {
	t.Helper()
	fs := &qjServer{regions: append([]string(nil), regions...), collections: make(map[string]CollectionDefinition), docs: make(map[string]map[string]*qjDoc)}
	fs.server = httptest.NewServer(http.HandlerFunc(fs.serve))
	t.Cleanup(fs.server.Close)
	return fs
}

func (fs *qjServer) newClient(t *testing.T) *Client {
	t.Helper()
	c, err := NewClient(ClientOptions{URL: fs.server.URL, APIKey: "test-key", MaxAttempts: 1})
	if err != nil {
		t.Fatal(err)
	}
	return c
}

func (fs *qjServer) nextVersionLocked() string {
	fs.seq++
	return time.Date(2026, 1, 1, 0, 0, 0, 0, time.UTC).Add(time.Duration(fs.seq) * time.Millisecond).Format(isoLayout)
}

func (fs *qjServer) putDocLocked(coll, id string, data map[string]any) *qjDoc {
	if fs.docs[coll] == nil {
		fs.docs[coll] = make(map[string]*qjDoc)
	}
	if id == "" {
		fs.seq++
		id = fmt.Sprintf("doc_%d", fs.seq)
	}
	v := fs.nextVersionLocked()
	cloned := cloneQJMap(data)
	delete(cloned, "id")
	d := &qjDoc{id: id, createdAt: v, updatedAt: v, data: cloned}
	fs.docs[coll][id] = d
	return d
}

func (fs *qjServer) getDocLocked(coll, id string) *qjDoc {
	if fs.docs[coll] == nil {
		return nil
	}
	return fs.docs[coll][id]
}

func cloneQJMap(src map[string]any) map[string]any {
	b, _ := json.Marshal(src)
	var out map[string]any
	_ = json.Unmarshal(b, &out)
	if out == nil {
		out = map[string]any{}
	}
	return out
}

func (fs *qjServer) docJSON(d *qjDoc) map[string]any {
	return map[string]any{"id": d.id, "createdAt": d.createdAt, "updatedAt": d.updatedAt, "data": cloneQJMap(d.data)}
}

func writeQJJSON(w http.ResponseWriter, status int, v any) {
	w.Header().Set("Content-Type", "application/json")
	w.WriteHeader(status)
	_ = json.NewEncoder(w).Encode(v)
}

func writeQJErr(w http.ResponseWriter, status int, code, msg string) {
	writeQJJSON(w, status, map[string]any{"code": code, "message": msg})
}

func (fs *qjServer) serve(w http.ResponseWriter, r *http.Request) {
	var body map[string]any
	if r.Body != nil {
		_ = json.NewDecoder(r.Body).Decode(&body)
	}
	path := r.URL.Path
	fs.mu.Lock()
	hook := fs.onRequest
	fs.mu.Unlock()
	if hook != nil {
		if status, resp, handled := hook(r.Method, path, body); handled {
			if status == 0 {
				hj, ok := w.(http.Hijacker)
				if ok {
					conn, _, err := hj.Hijack()
					if err == nil {
						_ = conn.Close()
						return
					}
				}
				writeQJErr(w, http.StatusBadGateway, "upstream_unavailable", "dropped")
				return
			}
			writeQJJSON(w, status, resp)
			return
		}
	}
	fs.mu.Lock()
	defer fs.mu.Unlock()
	parts := strings.Split(strings.Trim(path, "/"), "/")
	if len(parts) == 2 && parts[0] == "databases" && r.Method == http.MethodGet {
		fs.dbGets++
		writeQJJSON(w, http.StatusOK, map[string]any{"id": "db1", "projectId": "proj1", "name": parts[1], "regions": fs.regions})
		return
	}
	if len(parts) == 3 && parts[0] == "databases" && parts[2] == "collections" && r.Method == http.MethodPost {
		name, _ := body["name"].(string)
		if fs.createCollStatus != 0 {
			code := fs.createCollCode
			if code == "" {
				code = CodeConflict
			}
			writeQJErr(w, fs.createCollStatus, code, "already exists")
			return
		}
		if _, exists := fs.collections[name]; exists {
			writeQJErr(w, http.StatusConflict, CodeConflict, "already exists")
			return
		}
		var def CollectionDefinition
		b, _ := json.Marshal(body)
		_ = json.Unmarshal(b, &def)
		if def.Mode == "" {
			def.Mode = ModeSchemaless
		}
		fs.collections[name] = def
		fs.docs[name] = make(map[string]*qjDoc)
		writeQJJSON(w, http.StatusCreated, def)
		return
	}
	if len(parts) == 3 && parts[0] == "databases" && parts[2] == "transactions" && r.Method == http.MethodPost {
		rawOps, _ := body["operations"].([]any)
		results := make([]map[string]any, 0, len(rawOps))
		for _, item := range rawOps {
			op, _ := item.(map[string]any)
			coll, _ := op["collection"].(string)
			id, _ := op["id"].(string)
			data, _ := op["data"].(map[string]any)
			if op["op"] == "Create" {
				if id != "" && fs.getDocLocked(coll, id) != nil {
					writeQJErr(w, http.StatusConflict, CodeUniqueViolation, "exists")
					return
				}
				d := fs.putDocLocked(coll, id, data)
				results = append(results, map[string]any{"op": "Create", "collection": coll, "id": d.id, "document": fs.docJSON(d)})
			}
		}
		writeQJJSON(w, http.StatusOK, map[string]any{"results": results})
		return
	}
	if len(parts) >= 4 && parts[0] == "databases" && parts[2] == "collections" {
		coll := parts[3]
		if len(parts) == 4 && r.Method == http.MethodGet {
			def, ok := fs.collections[coll]
			if !ok {
				writeQJErr(w, http.StatusNotFound, CodeCollectionNotFound, "missing")
				return
			}
			writeQJJSON(w, http.StatusOK, def)
			return
		}
		if len(parts) == 5 && parts[4] == "indexes" && r.Method == http.MethodPost {
			if fs.createIndexStatus != 0 {
				writeQJErr(w, fs.createIndexStatus, CodeConflict, "index exists")
				return
			}
			def := fs.collections[coll]
			var idx IndexDefinition
			b, _ := json.Marshal(body)
			_ = json.Unmarshal(b, &idx)
			for _, existing := range def.Indexes {
				if existing.Name == idx.Name {
					writeQJErr(w, http.StatusConflict, CodeConflict, "index exists")
					return
				}
			}
			def.Indexes = append(def.Indexes, idx)
			fs.collections[coll] = def
			writeQJJSON(w, http.StatusCreated, def)
			return
		}
		if len(parts) == 5 && parts[4] == "documents" && r.Method == http.MethodPost {
			id, _ := body["id"].(string)
			if id != "" && fs.getDocLocked(coll, id) != nil {
				writeQJErr(w, http.StatusConflict, CodeUniqueViolation, "exists")
				return
			}
			d := fs.putDocLocked(coll, id, body)
			writeQJJSON(w, http.StatusCreated, fs.docJSON(d))
			return
		}
		if len(parts) == 5 && parts[4] == "documents" && r.Method == http.MethodGet {
			fs.lastListReq = map[string]any{"rawQuery": r.URL.RawQuery, "includeTotal": r.URL.Query().Get("includeTotal")}
			var req map[string]any
			if rawWhere := r.URL.Query().Get("where"); rawWhere != "" {
				var where map[string]any
				if json.Unmarshal([]byte(rawWhere), &where) == nil {
					req = map[string]any{"where": where}
				}
			}
			items := fs.queryLocked(coll, req)
			writeQJJSON(w, http.StatusOK, map[string]any{"items": items, "total": len(items), "limit": 50, "offset": 0})
			return
		}
		if len(parts) == 5 && parts[4] == "query" && r.Method == http.MethodPost {
			fs.lastQueryReq = body
			items := fs.queryLocked(coll, body)
			writeQJJSON(w, http.StatusOK, map[string]any{"items": items, "total": len(items), "limit": 50, "offset": 0})
			return
		}
		if len(parts) == 6 && parts[4] == "documents" {
			id := parts[5]
			expected := r.URL.Query().Get("expectedUpdatedAt")
			d := fs.getDocLocked(coll, id)
			switch r.Method {
			case http.MethodGet:
				if d == nil {
					writeQJErr(w, http.StatusNotFound, CodeDocumentNotFound, "missing")
					return
				}
				writeQJJSON(w, http.StatusOK, fs.docJSON(d))
				return
			case http.MethodPatch:
				if d == nil {
					writeQJErr(w, http.StatusNotFound, CodeDocumentNotFound, "missing")
					return
				}
				if expected != "" && d.updatedAt != expected {
					writeQJErr(w, http.StatusPreconditionFailed, CodePreconditionFailed, "stale")
					return
				}
				for k, v := range body {
					d.data[k] = v
				}
				d.updatedAt = fs.nextVersionLocked()
				writeQJJSON(w, http.StatusOK, fs.docJSON(d))
				return
			case http.MethodDelete:
				if d == nil {
					writeQJErr(w, http.StatusNotFound, CodeDocumentNotFound, "missing")
					return
				}
				if expected != "" && d.updatedAt != expected {
					writeQJErr(w, http.StatusPreconditionFailed, CodePreconditionFailed, "stale")
					return
				}
				delete(fs.docs[coll], id)
				writeQJJSON(w, http.StatusOK, map[string]any{"id": id, "deleted": true})
				return
			}
		}
	}
	writeQJErr(w, http.StatusNotFound, CodeNotFound, "unhandled "+r.Method+" "+path)
}

func (fs *qjServer) queryLocked(coll string, req map[string]any) []map[string]any {
	where, _ := req["where"].(map[string]any)
	var out []*qjDoc
	for _, d := range fs.docs[coll] {
		if matchQJWhere(d, where) {
			out = append(out, d)
		}
	}
	slices.SortFunc(out, func(a, b *qjDoc) int {
		da, oka := a.data["due_at"].(float64)
		db, okb := b.data["due_at"].(float64)
		if oka && okb && da != db {
			return cmp.Compare(da, db)
		}
		return strings.Compare(a.id, b.id)
	})
	items := make([]map[string]any, 0, len(out))
	for _, d := range out {
		items = append(items, fs.docJSON(d))
	}
	return items
}

func matchQJWhere(d *qjDoc, where map[string]any) bool {
	if len(where) == 0 {
		return true
	}
	op, _ := where["op"].(string)
	if op == string(OpAnd) {
		children, _ := where["children"].([]any)
		for _, n := range children {
			nm, _ := n.(map[string]any)
			if !matchQJWhere(d, nm) {
				return false
			}
		}
		return true
	}
	field, _ := where["field"].(string)
	val := where["value"]
	actual := d.data[field]
	switch op {
	case string(OpEq):
		return fmt.Sprint(actual) == fmt.Sprint(val)
	case string(OpIn):
		list, _ := val.([]any)
		for _, item := range list {
			if fmt.Sprint(actual) == fmt.Sprint(item) {
				return true
			}
		}
		return false
	case string(OpLte):
		af, aok := actual.(float64)
		vf, vok := val.(float64)
		return aok && vok && af <= vf
	}
	return true
}

func TestQueueImprovements(t *testing.T) {
	if DefaultQueueMaxAttempts != 5 || DefaultVisibilityTimeout != 30*time.Second || MinVisibilityTimeout != time.Second ||
		DefaultRetryBaseDelay != time.Second || DefaultRetryMaxDelay != 5*time.Minute || DefaultQueueScanLimit != 16 ||
		MaxQueueScanLimit != 100 || MaxQueueLeaseMessages != 100 {
		t.Fatal("unexpected queue constant value")
	}
	fs := newQJServer(t, []string{"gru"})
	db := fs.newClient(t).DB("app")
	for _, bad := range []string{"Bad", "1abc", "a-b", strings.Repeat("a", 64)} {
		if _, err := db.Queues(&QueueOptions{Collection: bad}); ErrorCode(err) != "queue_invalid_options" {
			t.Fatalf("expected queue_invalid_options for %q, got %v", bad, err)
		}
	}
	qc, err := db.Queues(&QueueOptions{Collection: "my_queue"})
	if err != nil {
		t.Fatal(err)
	}
	fs.createCollStatus = http.StatusConflict
	fs.createCollCode = CodeConflict
	fs.collections["my_queue"] = CollectionDefinition{Name: "my_queue", Mode: ModeSchemaless}
	fs.createIndexStatus = http.StatusConflict
	ready, err := qc.Ensure(context.Background())
	if err != nil {
		t.Fatalf("Ensure should ignore 409 on collection and index: %v", err)
	}
	if ready.Created || ready.Collection != "my_queue" {
		t.Fatalf("unexpected ready: %+v", ready)
	}
	fs.createCollStatus = 0
	fs.createIndexStatus = 0
	if _, err := QueueOfWithDecoder[int](qc, "orders", nil); ErrorCode(err) != "queue_invalid_options" {
		t.Fatalf("expected error for nil decoder, got %v", err)
	}
	q, err := QueueOfWithDecoder(qc, "orders", func(raw json.RawMessage) (int, error) {
		var n int
		if err := json.Unmarshal(raw, &n); err != nil {
			return 0, err
		}
		if n < 0 {
			return 0, errors.New("negative")
		}
		return n, nil
	})
	if err != nil {
		t.Fatal(err)
	}
	if q.CollectionName() != "my_queue" {
		t.Fatalf("got collection %q", q.CollectionName())
	}
	fs.mu.Lock()
	fs.putDocLocked("my_queue", "bad1", map[string]any{"format": 1, "tenant": "", "queue": "orders", "state": "ready", "payload": -5, "attempts": 0, "max_attempts": 3, "enqueued_at": 1, "visible_at": 1})
	fs.putDocLocked("my_queue", "future", map[string]any{"format": 1, "tenant": "", "queue": "orders", "state": "ready", "payload": 7, "attempts": 0, "max_attempts": 3, "enqueued_at": 1, "visible_at": time.Now().Add(time.Hour).UnixMilli()})
	fs.putDocLocked("my_queue", "done", map[string]any{"format": 1, "tenant": "", "queue": "orders", "state": "done", "payload": 7, "attempts": 1, "max_attempts": 3, "enqueued_at": 1, "visible_at": 1})
	fs.mu.Unlock()
	leases, err := q.LeaseMany(context.Background(), 5, 10*time.Second)
	if err != nil {
		t.Fatal(err)
	}
	if len(leases) != 0 {
		t.Fatalf("expected 0 leases, got %d", len(leases))
	}
	fs.mu.Lock()
	bad := fs.getDocLocked("my_queue", "bad1")
	fs.mu.Unlock()
	if bad.data["state"] != "dead" || bad.data["dead_reason"] != QueueReasonInvalidPayload {
		t.Fatalf("expected dead invalid_payload, got %+v", bad.data)
	}
	if !IsQueueStale(NewSdkError(KindInvalid, CodePreconditionFailed, "x", 0, nil)) {
		t.Fatal("IsQueueStale should match CodePreconditionFailed regardless of Kind")
	}
	if !IsQueueStale(NewSdkError(KindHTTP, "other", "x", http.StatusNotFound, nil)) {
		t.Fatal("IsQueueStale should match status 404")
	}
	if !IsQueueStale(NewSdkError(KindHTTP, "other", "x", http.StatusPreconditionFailed, nil)) {
		t.Fatal("IsQueueStale should match status 412")
	}
}

func TestJobsSetupScheduleAndNextSlot(t *testing.T) {
	ctx := context.Background()
	badFS := newQJServer(t, []string{"gru", "fra"})
	badJobs := badFS.newClient(t).DB("multi").Jobs(nil)
	if _, err := badJobs.Setup(ctx); ErrorCode(err) != "jobs_region_not_single" {
		t.Fatalf("expected jobs_region_not_single, got %v", err)
	}
	everyFS := newQJServer(t, nil)
	if _, err := everyFS.newClient(t).DB("all").Jobs(nil).Setup(ctx); ErrorCode(err) != "jobs_region_not_single" {
		t.Fatalf("expected jobs_region_not_single for empty regions, got %v", err)
	}
	fs := newQJServer(t, []string{"gru"})
	now := time.Date(2026, 2, 1, 10, 0, 0, 0, time.UTC)
	db := fs.newClient(t).DB("jobsdb")
	if _, err := db.Jobs(&JobsOptions{Collection: "Bad"}).Setup(ctx); ErrorCode(err) != "jobs_invalid_options" {
		t.Fatalf("expected jobs_invalid_options, got %v", err)
	}
	jobs := db.Jobs(&JobsOptions{Now: func() time.Time { return now }})
	res, err := jobs.Setup(ctx)
	if err != nil {
		t.Fatal(err)
	}
	if !res.Created || res.Region != "gru" || res.Collection != DefaultJobsCollection {
		t.Fatalf("unexpected setup result: %+v", res)
	}
	def := fs.collections[DefaultJobsCollection]
	if def.Mode != ModeSchema || len(def.Fields) != 19 || len(def.Indexes) != 1 || def.Indexes[0].Name != "jobs_due" {
		t.Fatalf("unexpected schema: mode=%s fields=%d indexes=%+v", def.Mode, len(def.Fields), def.Indexes)
	}
	fs.createCollStatus = http.StatusConflict
	fs.createIndexStatus = http.StatusConflict
	def.Indexes = nil
	fs.collections[DefaultJobsCollection] = def
	res2, err := jobs.Setup(ctx)
	if err != nil || res2.Created {
		t.Fatalf("expected idempotent setup with cached region, got %+v %v", res2, err)
	}
	if fs.dbGets != 1 {
		t.Fatalf("expected VerifyRegion cached to 1 call, got %d", fs.dbGets)
	}
	fs.collections[DefaultJobsCollection] = CollectionDefinition{Name: DefaultJobsCollection, Mode: ModeSchemaless}
	if _, err := jobs.Setup(ctx); ErrorCode(err) != "jobs_invalid_record" {
		t.Fatalf("expected jobs_invalid_record, got %v", err)
	}
	req := jobsCollectionRequest(DefaultJobsCollection)
	fs.collections[DefaultJobsCollection] = CollectionDefinition{Name: req.Name, Mode: req.Mode, Fields: req.Fields, Indexes: req.Indexes}
	fs.createCollStatus = 0
	fs.createIndexStatus = 0
	fs.onRequest = func(method, path string, body map[string]any) (int, any, bool) {
		if method == http.MethodPost && strings.HasSuffix(path, "/transactions") {
			fs.mu.Lock()
			fs.putDocLocked(DefaultJobsCollection, "custom-1", map[string]any{"name": "email", "payload": map[string]any{"to": "a@b.c"}, "status": "scheduled", "run_at": now.UnixMilli(), "slot_at": now.UnixMilli(), "due_at": now.UnixMilli(), "attempt": 0, "max_attempts": 3, "retry_delay_ms": 10000, "backoff": "exponential", "runs": 0})
			fs.mu.Unlock()
			return http.StatusOK, map[string]any{"results": []map[string]any{{"op": "Create", "collection": DefaultJobsCollection, "id": "custom-1"}}}, true
		}
		return 0, nil, false
	}
	rec, err := jobs.Schedule(ctx, "email", map[string]string{"to": "a@b.c"}, &JobScheduleOptions{ID: "custom-1"})
	if err != nil {
		t.Fatal(err)
	}
	if rec.ID != "custom-1" || rec.Name != "email" {
		t.Fatalf("unexpected custom job: %+v", rec)
	}
	fs.onRequest = nil
	if _, err := jobs.Schedule(ctx, "email", nil, &JobScheduleOptions{ID: "custom-1"}); ErrorCode(err) != "job_exists" {
		t.Fatalf("expected job_exists on duplicate custom id, got %v", err)
	}
	afterRec, err := jobs.After(ctx, 5*time.Second, "email", nil, nil)
	if err != nil || !afterRec.RunAt.Equal(now.Add(5*time.Second)) {
		t.Fatalf("unexpected After result: %+v %v", afterRec, err)
	}
	everyRec, err := jobs.Every(ctx, 10*time.Second, "tick", nil, nil)
	if err != nil || everyRec.Interval != 10*time.Second || !everyRec.RunAt.Equal(now.Add(10*time.Second)) {
		t.Fatalf("unexpected Every result: %+v %v", everyRec, err)
	}
	if got := nextJobSlot(1000, 1000, 1000); got != 2000 {
		t.Fatalf("nextJobSlot exact boundary = %d, want 2000", got)
	}
	if got := nextJobSlot(1000, 1000, 3500); got != 4000 {
		t.Fatalf("nextJobSlot missed slots = %d, want 4000", got)
	}
	if got := nextJobSlot(1000, 1000, 500); got != 2000 {
		t.Fatalf("nextJobSlot early = %d, want 2000", got)
	}
	if missing, err := jobs.Get(ctx, "missing-id"); err != nil || missing != nil {
		t.Fatalf("expected nil,nil on 404 Get, got %+v %v", missing, err)
	}
	page, err := jobs.List(ctx, &ListJobsOptions{Status: []JobStatus{JobStatusScheduled}, Name: []string{"email"}, Limit: 10})
	if err != nil || len(page.Items) != 2 {
		t.Fatalf("unexpected List: %+v %v", page, err)
	}
	if fs.lastListReq["includeTotal"] != "false" {
		if inc, _ := fs.lastQueryReq["includeTotal"].(bool); inc {
			t.Fatal("List must set includeTotal=false")
		}
	}
	removed, err := jobs.Remove(ctx, "missing-id")
	if err != nil || removed {
		t.Fatalf("expected false on missing Remove, got %v %v", removed, err)
	}
	var cancelHits atomic.Int32
	fs.onRequest = func(method, path string, body map[string]any) (int, any, bool) {
		if method == http.MethodPatch && strings.HasSuffix(path, "/documents/custom-1") {
			if cancelHits.Add(1) <= 2 {
				return http.StatusPreconditionFailed, map[string]any{"code": CodePreconditionFailed, "message": "stale"}, true
			}
		}
		return 0, nil, false
	}
	cancelled, err := jobs.Cancel(ctx, "custom-1")
	if err != nil || cancelled.Status != JobStatusCancelled || cancelHits.Load() != 3 {
		t.Fatalf("unexpected Cancel: %+v hits=%d err=%v", cancelled, cancelHits.Load(), err)
	}
	fs.onRequest = nil
	if ok, err := jobs.Remove(ctx, "custom-1"); err != nil || !ok {
		t.Fatalf("expected true Remove, got %v %v", ok, err)
	}
}

func TestJobsWorkerLifecycleAndRecovery(t *testing.T) {
	ctx := context.Background()
	fs := newQJServer(t, []string{"gru"})
	now := time.Date(2026, 2, 1, 10, 0, 0, 0, time.UTC)
	jobs := fs.newClient(t).DB("jobsdb").Jobs(&JobsOptions{Now: func() time.Time { return now }})
	if _, err := jobs.Setup(ctx); err != nil {
		t.Fatal(err)
	}
	if _, err := jobs.Schedule(ctx, "typed", map[string]int{"n": 7}, &JobScheduleOptions{ID: "j-typed"}); err != nil {
		t.Fatal(err)
	}
	if _, err := jobs.Schedule(ctx, "panic", nil, &JobScheduleOptions{ID: "j-panic", MaxAttempts: 1}); err != nil {
		t.Fatal(err)
	}
	if _, err := jobs.Schedule(ctx, "retry", nil, &JobScheduleOptions{ID: "j-retry", MaxAttempts: 3, RetryDelay: Ptr(5 * time.Second), Backoff: JobBackoffFixed}); err != nil {
		t.Fatal(err)
	}
	if _, err := jobs.Every(ctx, 10*time.Second, "cron", nil, &JobScheduleOptions{ID: "j-cron", StartAt: &now}); err != nil {
		t.Fatal(err)
	}
	fs.mu.Lock()
	fs.putDocLocked(DefaultJobsCollection, "j-exhaust", map[string]any{"name": "typed", "payload": map[string]int{"n": 1}, "status": "running", "run_at": now.UnixMilli(), "slot_at": now.UnixMilli(), "due_at": now.UnixMilli() - 1, "attempt": 3, "max_attempts": 3, "retry_delay_ms": 1000, "backoff": "fixed", "runs": 0})
	fs.putDocLocked(DefaultJobsCollection, "j-invalid", map[string]any{"name": "typed", "status": "scheduled", "due_at": now.UnixMilli() - 1})
	fs.mu.Unlock()
	var gotVal atomic.Int64
	w := jobs.Worker(JobHandlers{
		"typed": TypedJobHandler(func(ctx context.Context, payload struct{ N int }, job *JobContext) error {
			gotVal.Store(int64(payload.N))
			return nil
		}),
		"panic": func(ctx context.Context, payload json.RawMessage, job *JobContext) error { panic("boom") },
		"retry": func(ctx context.Context, payload json.RawMessage, job *JobContext) error {
			return errors.New("temporary")
		},
		"cron": func(ctx context.Context, payload json.RawMessage, job *JobContext) error { return nil },
	}, &JobWorkerOptions{Concurrency: 4})
	report, err := w.RunOnce(ctx, now)
	if err != nil {
		t.Fatal(err)
	}
	if gotVal.Load() != 7 {
		t.Fatalf("typed handler got %d, want 7", gotVal.Load())
	}
	byID := make(map[string]JobRunResult, len(report.Results))
	for _, r := range report.Results {
		byID[r.ID] = r
	}
	if byID["j-typed"].Outcome != JobOutcomeSucceeded {
		t.Fatalf("j-typed outcome=%s", byID["j-typed"].Outcome)
	}
	if byID["j-panic"].Outcome != JobOutcomeFailed || byID["j-panic"].Error != "boom" {
		t.Fatalf("j-panic=%+v", byID["j-panic"])
	}
	if byID["j-retry"].Outcome != JobOutcomeRetryScheduled || !byID["j-retry"].NextRunAt.Equal(now.Add(5*time.Second)) {
		t.Fatalf("j-retry=%+v", byID["j-retry"])
	}
	if byID["j-cron"].Outcome != JobOutcomeRescheduled || !byID["j-cron"].NextRunAt.Equal(now.Add(10*time.Second)) {
		t.Fatalf("j-cron=%+v", byID["j-cron"])
	}
	if byID["j-exhaust"].Outcome != JobOutcomeFailed || report.Recovered != 1 {
		t.Fatalf("j-exhaust=%+v recovered=%d", byID["j-exhaust"], report.Recovered)
	}
	if byID["j-invalid"].Outcome != JobOutcomeInvalidRecord {
		t.Fatalf("j-invalid=%+v", byID["j-invalid"])
	}
}

func TestJobsClaimAndCompletionUnknownRecovery(t *testing.T) {
	ctx := context.Background()
	fs := newQJServer(t, []string{"gru"})
	now := time.Date(2026, 2, 1, 10, 0, 0, 0, time.UTC)
	jobs := fs.newClient(t).DB("jobsdb").Jobs(&JobsOptions{Now: func() time.Time { return now }})
	if _, err := jobs.Setup(ctx); err != nil {
		t.Fatal(err)
	}
	if _, err := jobs.Schedule(ctx, "work", nil, &JobScheduleOptions{ID: "j-rec"}); err != nil {
		t.Fatal(err)
	}
	var patchCount atomic.Int32
	fs.onRequest = func(method, path string, body map[string]any) (int, any, bool) {
		if method == http.MethodPatch && strings.HasSuffix(path, "/documents/j-rec") {
			n := patchCount.Add(1)
			fs.mu.Lock()
			d := fs.getDocLocked(DefaultJobsCollection, "j-rec")
			for k, v := range body {
				d.data[k] = v
			}
			d.updatedAt = fs.nextVersionLocked()
			fs.mu.Unlock()
			if n == 1 {
				return 0, nil, true
			}
			if n == 2 {
				return http.StatusPreconditionFailed, map[string]any{"code": CodePreconditionFailed, "message": "conflict"}, true
			}
		}
		return 0, nil, false
	}
	w := jobs.Worker(JobHandlers{
		"work": func(ctx context.Context, payload json.RawMessage, job *JobContext) error { return nil },
	}, nil)
	report, err := w.RunOnce(ctx, now)
	if err != nil {
		t.Fatal(err)
	}
	if report.Claimed != 1 || len(report.Results) != 1 || report.Results[0].Outcome != JobOutcomeSucceeded {
		t.Fatalf("expected recovered claim and finished_token completion, got %+v", report)
	}
}

func TestJobsWorkerConcurrencyReentrancyHeartbeatLeaseLossAndGracefulShutdown(t *testing.T) {
	ctx := context.Background()
	fs := newQJServer(t, []string{"gru"})
	now := time.Now().UTC()
	jobs := fs.newClient(t).DB("jobsdb").Jobs(&JobsOptions{Now: func() time.Time { return now }})
	if _, err := jobs.Setup(ctx); err != nil {
		t.Fatal(err)
	}
	for i := range 3 {
		if _, err := jobs.Schedule(ctx, "slow", nil, &JobScheduleOptions{ID: fmt.Sprintf("j-%d", i)}); err != nil {
			t.Fatal(err)
		}
	}
	var active, maxActive atomic.Int32
	started := make(chan string, 3)
	release := make(chan struct{})
	w := jobs.Worker(JobHandlers{
		"slow": func(jobCtx context.Context, payload json.RawMessage, job *JobContext) error {
			cur := active.Add(1)
			for {
				prev := maxActive.Load()
				if cur <= prev || maxActive.CompareAndSwap(prev, cur) {
					break
				}
			}
			started <- job.ID
			defer active.Add(-1)
			select {
			case <-release:
				return nil
			case <-jobCtx.Done():
				return jobCtx.Err()
			}
		},
	}, &JobWorkerOptions{Concurrency: 2, Poll: 100 * time.Millisecond, Lease: 5 * time.Second})
	runCtx, cancel := context.WithCancel(ctx)
	done := make(chan *JobRunSummary, 1)
	go func() {
		sum, err := w.Run(runCtx)
		if err != nil {
			t.Errorf("Run failed: %v", err)
		}
		done <- sum
	}()
	id1 := <-started
	id2 := <-started
	if _, err := w.Run(runCtx); ErrorCode(err) != "jobs_invalid_options" {
		t.Fatalf("expected re-entrancy error, got %v", err)
	}
	cancel()
	select {
	case <-done:
		t.Fatal("Run exited before in-flight handlers finished")
	case <-time.After(100 * time.Millisecond):
	}
	close(release)
	sum := <-done
	if maxActive.Load() > 2 || sum.Claimed != 2 || sum.Results != 2 {
		t.Fatalf("unexpected summary=%+v maxActive=%d ids=%s,%s", sum, maxActive.Load(), id1, id2)
	}
	if _, err := jobs.Schedule(ctx, "lose", nil, &JobScheduleOptions{ID: "j-lose"}); err != nil {
		t.Fatal(err)
	}
	var hbLost atomic.Bool
	var hbAttempts atomic.Int32
	fs.onRequest = func(method, path string, body map[string]any) (int, any, bool) {
		if method == http.MethodPatch && strings.HasSuffix(path, "/documents/j-lose") {
			if _, isHB := body["lease_until"]; isHB && body["status"] == nil {
				hbAttempts.Add(1)
				return http.StatusPreconditionFailed, map[string]any{"code": CodePreconditionFailed, "message": "stolen"}, true
			}
		}
		return 0, nil, false
	}
	w2 := jobs.Worker(JobHandlers{
		"lose": func(jobCtx context.Context, payload json.RawMessage, job *JobContext) error {
			select {
			case <-jobCtx.Done():
				hbLost.Store(true)
				return jobCtx.Err()
			case <-time.After(4 * time.Second):
				return nil
			}
		},
	}, &JobWorkerOptions{Lease: 5 * time.Second, Concurrency: 1})
	report, err := w2.RunOnce(ctx)
	if err != nil {
		t.Fatal(err)
	}
	if !hbLost.Load() || hbAttempts.Load() == 0 || report.Results[0].Outcome != JobOutcomeLeaseLost {
		t.Fatalf("expected heartbeat lease loss, hbLost=%v attempts=%d report=%+v", hbLost.Load(), hbAttempts.Load(), report)
	}
	fs.onRequest = nil
	if rec, err := jobs.Get(ctx, id1); err != nil || rec == nil || rec.Status != JobStatusSucceeded {
		t.Fatalf("expected %s succeeded, got %+v %v", id1, rec, err)
	}
	if !slices.Equal([]JobStatus{JobStatusScheduled, JobStatusRunning, JobStatusSucceeded, JobStatusFailed, JobStatusCancelled}, []JobStatus{"scheduled", "running", "succeeded", "failed", "cancelled"}) {
		t.Fatal("status enum mismatch")
	}
}
